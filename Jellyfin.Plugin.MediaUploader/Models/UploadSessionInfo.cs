namespace Jellyfin.Plugin.MediaUploader.Models;

using System;

/// <summary>
/// Metadata persisted next to a partial upload so sessions survive server restarts.
/// </summary>
public class UploadSessionInfo
{
    /// <summary>
    /// Gets or sets the sanitized target file name.
    /// </summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total file size in bytes.
    /// </summary>
    public long FileSize { get; set; }

    /// <summary>
    /// Gets or sets when the session was created (UTC).
    /// </summary>
    public DateTime CreatedUtc { get; set; }
}
