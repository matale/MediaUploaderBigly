using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaUploader.Models;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaUploader
{
    /// <summary>
    /// API controller for media uploads.
    /// </summary>
    /// <remarks>
    /// Two ways to upload:
    /// <list type="bullet">
    /// <item>Chunked, resumable (recommended, used by the upload page): create a session, PUT the file in
    /// sequential raw-byte chunks, then complete it. Works for files of any size and through reverse proxies
    /// that cap request size.</item>
    /// <item>Classic multipart POST to <c>Upload</c> with one or more files. Limited to 10 GB per request.</item>
    /// </list>
    /// Partial uploads live in a hidden folder inside the upload directory (ignored by Jellyfin library scans)
    /// and are only moved to their final name once complete. Existing files are never overwritten.
    /// </remarks>
    [ApiController]
    [AllowAnonymous] // Upload actions enforce auth via [UploadAuthorization], which honours the plugin setting.
    [Route("Plugins/MediaUploader")]
    public class MediaUploadController : ControllerBase
    {
        /// <summary>
        /// Largest chunk the server accepts, in bytes.
        /// </summary>
        public const long MaxChunkBytes = 64L * 1024 * 1024;

        private const string TempFolderName = ".mediauploader-tmp";
        private const long LegacyRequestLimit = 10L * 1024 * 1024 * 1024;
        private static readonly TimeSpan _staleSessionAge = TimeSpan.FromDays(2);
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.Ordinal);
        private static readonly SemaphoreSlim _finalizeLock = new(1, 1);

        private readonly ILogger<MediaUploadController> _logger;
        private readonly IFileSystem _fileSystem;

        /// <summary>
        /// Initializes a new instance of the <see cref="MediaUploadController"/> class.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        /// <param name="fileSystem">The file system abstraction instance.</param>
        public MediaUploadController(ILogger<MediaUploadController> logger, IFileSystem fileSystem)
        {
            _logger = logger;
            _fileSystem = fileSystem;
        }

        /// <summary>
        /// Starts a chunked upload session.
        /// </summary>
        /// <param name="request">File name and total size.</param>
        /// <returns>The new session, including the chunk size to use.</returns>
        [HttpPost("Upload/Sessions")]
        [UploadAuthorization]
        public async Task<ActionResult<UploadStatus>> CreateSession([FromBody] CreateUploadRequest request)
        {
            if (!TryGetUploadDirectory(out var uploadDir, out var error))
            {
                return error;
            }

            if (request is null || request.FileSize <= 0)
            {
                return BadRequest("FileName and a positive FileSize are required.");
            }

            var safeName = SanitizeFileName(request.FileName);
            if (safeName is null)
            {
                return BadRequest("Invalid file name.");
            }

            var tempDir = Path.Combine(uploadDir, TempFolderName);
            Directory.CreateDirectory(tempDir);
            CleanupStaleSessions(tempDir);

            if (!HasFreeSpace(uploadDir, request.FileSize))
            {
                return StatusCode(StatusCodes.Status507InsufficientStorage, "Not enough free disk space for this file.");
            }

            var id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var info = new UploadSessionInfo { FileName = safeName, FileSize = request.FileSize, CreatedUtc = DateTime.UtcNow };

            var infoStream = new FileStream(InfoPath(tempDir, id), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using (infoStream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(infoStream, info).ConfigureAwait(false);
            }

            await using (new FileStream(PartPath(tempDir, id), FileMode.CreateNew, FileAccess.Write, FileShare.None).ConfigureAwait(false))
            {
            }

            _logger.LogInformation("Media Uploader: Started upload {UploadId} for '{FileName}' ({FileSize} bytes)", id, safeName, request.FileSize);
            return Ok(ToStatus(id, info, 0));
        }

        /// <summary>
        /// Gets the state of an upload session, e.g. to resume after a lost connection.
        /// </summary>
        /// <param name="uploadId">The session id.</param>
        /// <returns>The session state.</returns>
        [HttpGet("Upload/Sessions/{uploadId}")]
        [UploadAuthorization]
        public async Task<ActionResult<UploadStatus>> GetSession([FromRoute] Guid uploadId)
        {
            var session = await LoadSession(uploadId).ConfigureAwait(false);
            if (session.Error is not null)
            {
                return session.Error;
            }

            var id = session.Id;

            return Ok(ToStatus(id, session.Info!, new FileInfo(session.PartPath!).Length));
        }

        /// <summary>
        /// Appends one chunk (raw request body) to an upload session.
        /// </summary>
        /// <param name="uploadId">The session id.</param>
        /// <param name="offset">Byte offset of this chunk; must equal the number of bytes already received.</param>
        /// <returns>The updated session state. 409 with the current state if the offset does not match.</returns>
        [HttpPut("Upload/Sessions/{uploadId}")]
        [UploadAuthorization]
        [RequestSizeLimit(MaxChunkBytes + (1024 * 1024))]
        public async Task<ActionResult<UploadStatus>> UploadChunk([FromRoute] Guid uploadId, [FromQuery] long offset)
        {
            var session = await LoadSession(uploadId).ConfigureAwait(false);
            if (session.Error is not null)
            {
                return session.Error;
            }

            var id = session.Id;

            var info = session.Info!;
            var partPath = session.PartPath!;
            var length = Request.ContentLength;
            if (length is null)
            {
                return StatusCode(StatusCodes.Status411LengthRequired, "Content-Length header is required.");
            }

            if (length > MaxChunkBytes)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, $"Chunks may be at most {MaxChunkBytes} bytes.");
            }

            var gate = _sessionLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(30), HttpContext.RequestAborted).ConfigureAwait(false))
            {
                return Conflict("Another chunk for this upload is still being written.");
            }

            try
            {
                if (!System.IO.File.Exists(partPath))
                {
                    return NotFound("Upload session not found.");
                }

                var received = new FileInfo(partPath).Length;
                if (offset != received)
                {
                    // Lets the client resynchronise, e.g. after a retry of a chunk that actually arrived.
                    return Conflict(ToStatus(id, info, received));
                }

                if (offset + length > info.FileSize)
                {
                    return BadRequest("Chunk extends past the declared file size.");
                }

                var fs = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
                await using (fs.ConfigureAwait(false))
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    try
                    {
                        await Request.Body.CopyToAsync(fs, 1024 * 1024, HttpContext.RequestAborted).ConfigureAwait(false);
                        await fs.FlushAsync(HttpContext.RequestAborted).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException)
                    {
                        // Drop the partial chunk so the client can resend it from the same offset.
                        fs.SetLength(offset);
                        _logger.LogWarning("Media Uploader: Chunk at offset {Offset} for {UploadId} was interrupted: {Message}", offset, id, ex.Message);
                        return BadRequest("Chunk transfer was interrupted; resend it.");
                    }

                    if (fs.Length != offset + length)
                    {
                        fs.SetLength(offset);
                        return BadRequest("Chunk body did not match Content-Length; resend it.");
                    }

                    return Ok(ToStatus(id, info, fs.Length));
                }
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Finishes an upload session: moves the file into the upload directory under a unique name.
        /// </summary>
        /// <param name="uploadId">The session id.</param>
        /// <returns>The final state; <see cref="UploadStatus.SavedAs"/> holds the saved file name.</returns>
        [HttpPost("Upload/Sessions/{uploadId}/Complete")]
        [UploadAuthorization]
        public async Task<ActionResult<UploadStatus>> CompleteSession([FromRoute] Guid uploadId)
        {
            var session = await LoadSession(uploadId).ConfigureAwait(false);
            if (session.Error is not null)
            {
                return session.Error;
            }

            var id = session.Id;

            var info = session.Info!;
            var gate = _sessionLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            try
            {
                if (!System.IO.File.Exists(session.PartPath!))
                {
                    return NotFound("Upload session not found.");
                }

                var received = new FileInfo(session.PartPath!).Length;
                if (received != info.FileSize)
                {
                    return Conflict(ToStatus(id, info, received));
                }

                var finalPath = await MoveToUploadDirectory(session.PartPath!, session.UploadDir!, info.FileName).ConfigureAwait(false);
                System.IO.File.Delete(InfoPath(session.TempDir!, id));
                _logger.LogInformation("Media Uploader: Upload {UploadId} saved to '{FinalPath}'", id, finalPath);

                var status = ToStatus(id, info, received);
                status.SavedAs = Path.GetFileName(finalPath);
                return Ok(status);
            }
            finally
            {
                gate.Release();
                _sessionLocks.TryRemove(id, out _);
            }
        }

        /// <summary>
        /// Cancels an upload session and deletes its partial data.
        /// </summary>
        /// <param name="uploadId">The session id.</param>
        /// <returns>204 when deleted.</returns>
        [HttpDelete("Upload/Sessions/{uploadId}")]
        [UploadAuthorization]
        public async Task<IActionResult> CancelSession([FromRoute] Guid uploadId)
        {
            var session = await LoadSession(uploadId).ConfigureAwait(false);
            if (session.Error is not null)
            {
                return session.Error;
            }

            var id = session.Id;

            var gate = _sessionLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            try
            {
                System.IO.File.Delete(session.PartPath!);
                System.IO.File.Delete(InfoPath(session.TempDir!, id));
            }
            finally
            {
                gate.Release();
                _sessionLocks.TryRemove(id, out _);
            }

            _logger.LogInformation("Media Uploader: Upload {UploadId} cancelled", id);
            return NoContent();
        }

        /// <summary>
        /// Classic upload: one or more files in a single multipart/form-data request (any field name).
        /// Limited to 10 GB per request; use the session endpoints for larger files.
        /// </summary>
        /// <returns>A message listing the saved file names.</returns>
        [HttpPost("Upload")]
        [UploadAuthorization]
        [RequestSizeLimit(LegacyRequestLimit)]
        [RequestFormLimits(MultipartBodyLengthLimit = LegacyRequestLimit)]
        public async Task<IActionResult> UploadFile()
        {
            if (!TryGetUploadDirectory(out var uploadDir, out var error))
            {
                return error;
            }

            if (!Request.HasFormContentType)
            {
                return BadRequest("Expected multipart/form-data.");
            }

            var form = await Request.ReadFormAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            if (form.Files.Count == 0)
            {
                return BadRequest("No file uploaded.");
            }

            var tempDir = Path.Combine(uploadDir, TempFolderName);
            Directory.CreateDirectory(tempDir);
            var saved = new List<string>();

            foreach (var file in form.Files)
            {
                var safeName = SanitizeFileName(file.FileName);
                if (safeName is null || file.Length == 0)
                {
                    return BadRequest($"Invalid or empty file: '{file.FileName}'. Saved so far: {string.Join(", ", saved)}");
                }

                var partPath = PartPath(tempDir, Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
                try
                {
                    var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
                    await using (fs.ConfigureAwait(false))
                    {
                        await file.CopyToAsync(fs, HttpContext.RequestAborted).ConfigureAwait(false);
                    }

                    var finalPath = await MoveToUploadDirectory(partPath, uploadDir, safeName).ConfigureAwait(false);
                    saved.Add(Path.GetFileName(finalPath));
                    _logger.LogInformation("Media Uploader: Saved '{FinalPath}' ({Length} bytes)", finalPath, file.Length);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    TryDelete(partPath);
                    _logger.LogError(ex, "Media Uploader: Error saving '{FileName}'", safeName);
                    return StatusCode(StatusCodes.Status500InternalServerError, $"Error saving '{safeName}': {ex.Message}. Saved so far: {string.Join(", ", saved)}");
                }
            }

            return Ok(saved.Count == 1
                ? $"File {saved[0]} uploaded successfully."
                : $"{saved.Count} files uploaded successfully: {string.Join(", ", saved)}");
        }

        /// <summary>
        /// Public settings the upload page needs before the user enters a key.
        /// </summary>
        /// <returns>Whether a key is required, and the chunk size.</returns>
        [HttpGet("Upload/Settings")]
        public ActionResult<UploadSettings> GetSettings() => Ok(new UploadSettings
        {
            RequireAuthentication = Plugin.Instance?.Configuration.RequireAuthentication ?? true,
            ChunkSize = GetChunkSize(),
        });

        /// <summary>
        /// Serves the standalone upload page.
        /// </summary>
        /// <returns>The HTML page.</returns>
        [HttpGet("Page")]
        [Produces("text/html")]
        public IActionResult GetUploadPage()
        {
            const string ResourceName = "Jellyfin.Plugin.MediaUploader.Web.uploadPage.html";
            using var stream = typeof(MediaUploadController).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                _logger.LogError("Media Uploader: Could not find embedded resource {ResourceName}", ResourceName);
                return NotFound($"Resource not found: {ResourceName}");
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return Content(reader.ReadToEnd(), "text/html", Encoding.UTF8);
        }

        private static long GetChunkSize()
        {
            var mb = Plugin.Instance?.Configuration.ChunkSizeMb ?? 16;
            return Math.Clamp(mb, 1, (int)(MaxChunkBytes / (1024 * 1024))) * 1024L * 1024L;
        }

        private static UploadStatus ToStatus(string id, UploadSessionInfo info, long received) => new()
        {
            UploadId = id,
            FileName = info.FileName,
            FileSize = info.FileSize,
            Received = received,
            ChunkSize = GetChunkSize(),
        };

        private static string InfoPath(string tempDir, string id) => Path.Combine(tempDir, id + ".json");

        private static string PartPath(string tempDir, string id) => Path.Combine(tempDir, id + ".part");

        private static void TryDelete(string path)
        {
            try
            {
                System.IO.File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static bool HasFreeSpace(string directory, long bytes)
        {
            try
            {
                var full = Path.GetFullPath(directory);

                // On Unix DriveInfo accepts any path (statvfs); on Windows it needs the drive root.
                var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(full)! : full);
                return drive.AvailableFreeSpace >= bytes;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // Network shares etc.: can't tell, so don't block the upload.
                return true;
            }
        }

        private bool TryGetUploadDirectory(out string uploadDir, out ActionResult error)
        {
            uploadDir = string.Empty;
            error = null!;
            var configured = Plugin.Instance?.Configuration.UploadPath;
            if (string.IsNullOrWhiteSpace(configured))
            {
                _logger.LogError("Media Uploader: Upload path is not configured in plugin settings!");
                error = StatusCode(StatusCodes.Status500InternalServerError, "Upload path is not configured in plugin settings.");
                return false;
            }

            uploadDir = Path.GetFullPath(configured);
            if (!Directory.Exists(uploadDir))
            {
                _logger.LogError("Media Uploader: Upload directory '{UploadDir}' does not exist", uploadDir);
                error = StatusCode(StatusCodes.Status500InternalServerError, "Upload directory does not exist on the server.");
                return false;
            }

            return true;
        }

        private string? SanitizeFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            // Strip any client-side path (both separator styles), invalid characters and leading dots
            // (dot-files are hidden from Jellyfin and could clash with the temp folder).
            var name = fileName.Replace('\\', '/');
            name = name[(name.LastIndexOf('/') + 1)..];
            name = _fileSystem.GetValidFilename(name).Trim().TrimStart('.');
            return name.Length == 0 ? null : name;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "File names are sanitized and every target is checked to resolve inside the upload directory.")]
        private async Task<string> MoveToUploadDirectory(string partPath, string uploadDir, string fileName)
        {
            var baseName = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            var prefix = uploadDir.EndsWith(Path.DirectorySeparatorChar) ? uploadDir : uploadDir + Path.DirectorySeparatorChar;

            await _finalizeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                for (var i = 0; ; i++)
                {
                    var candidate = i == 0 ? fileName : string.Create(CultureInfo.InvariantCulture, $"{baseName} ({i}){extension}");
                    var target = Path.GetFullPath(Path.Combine(uploadDir, candidate));
                    if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("Resolved target path is outside the upload directory.");
                    }

                    if (System.IO.File.Exists(target) || Directory.Exists(target))
                    {
                        continue;
                    }

                    System.IO.File.Move(partPath, target, overwrite: false);
                    return target;
                }
            }
            finally
            {
                _finalizeLock.Release();
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "The id is a parsed Guid formatted as 32 hex digits.")]
        private async Task<SessionLookup> LoadSession(Guid uploadGuid)
        {
            if (!TryGetUploadDirectory(out var uploadDir, out var error))
            {
                return new SessionLookup { Error = error };
            }

            // Re-format the parsed id so only hex digits ever reach a file path.
            var uploadId = uploadGuid.ToString("N", CultureInfo.InvariantCulture);
            var tempDir = Path.Combine(uploadDir, TempFolderName);
            var infoPath = InfoPath(tempDir, uploadId);
            var partPath = PartPath(tempDir, uploadId);
            if (!System.IO.File.Exists(infoPath) || !System.IO.File.Exists(partPath))
            {
                return new SessionLookup { Error = NotFound("Upload session not found (it may have expired or been completed).") };
            }

            UploadSessionInfo? info;
            var stream = new FileStream(infoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using (stream.ConfigureAwait(false))
            {
                info = await JsonSerializer.DeserializeAsync<UploadSessionInfo>(stream).ConfigureAwait(false);
            }

            if (info is null || SanitizeFileName(info.FileName) != info.FileName)
            {
                return new SessionLookup { Error = StatusCode(StatusCodes.Status500InternalServerError, "Upload session metadata is corrupt.") };
            }

            return new SessionLookup { Id = uploadId, Info = info, UploadDir = uploadDir, TempDir = tempDir, PartPath = partPath };
        }

        private void CleanupStaleSessions(string tempDir)
        {
            // A session is stale when its data file has not grown for a while; its .json is removed with it.
            var cutoff = DateTime.UtcNow - _staleSessionAge;
            foreach (var path in Directory.EnumerateFiles(tempDir))
            {
                try
                {
                    var partPath = Path.ChangeExtension(path, ".part");
                    var lastActivity = System.IO.File.Exists(partPath)
                        ? System.IO.File.GetLastWriteTimeUtc(partPath)
                        : System.IO.File.GetLastWriteTimeUtc(path);
                    if (lastActivity < cutoff)
                    {
                        System.IO.File.Delete(path);
                        _logger.LogInformation("Media Uploader: Removed stale partial upload file '{Path}'", path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("Media Uploader: Could not remove stale file '{Path}': {Message}", path, ex.Message);
                }
            }
        }

        private sealed class SessionLookup
        {
            public ActionResult? Error { get; init; }

            public string Id { get; init; } = string.Empty;

            public UploadSessionInfo? Info { get; init; }

            public string? UploadDir { get; init; }

            public string? TempDir { get; init; }

            public string? PartPath { get; init; }
        }
    }
}
