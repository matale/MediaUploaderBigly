namespace Jellyfin.Plugin.MediaUploader.Models;

/// <summary>
/// Request body for starting a chunked upload session.
/// </summary>
public class CreateUploadRequest
{
    /// <summary>
    /// Gets or sets the original file name.
    /// </summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total size of the file in bytes.
    /// </summary>
    public long FileSize { get; set; }
}
