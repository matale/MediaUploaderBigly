namespace Jellyfin.Plugin.MediaUploader.Models;

/// <summary>
/// State of a chunked upload session, returned by every session endpoint.
/// </summary>
public class UploadStatus
{
    /// <summary>
    /// Gets or sets the upload session id.
    /// </summary>
    public string UploadId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the sanitized file name the upload will be saved as (before de-duplication).
    /// </summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total file size in bytes.
    /// </summary>
    public long FileSize { get; set; }

    /// <summary>
    /// Gets or sets the number of bytes the server has stored so far. The next chunk must start at this offset.
    /// </summary>
    public long Received { get; set; }

    /// <summary>
    /// Gets or sets the chunk size the client should use, in bytes.
    /// </summary>
    public long ChunkSize { get; set; }

    /// <summary>
    /// Gets or sets the final file name once the upload is complete; otherwise null.
    /// </summary>
    public string? SavedAs { get; set; }
}
