namespace Jellyfin.Plugin.MediaUploader.Models;

/// <summary>
/// Public upload settings, readable without authentication.
/// </summary>
public class UploadSettings
{
    /// <summary>
    /// Gets or sets a value indicating whether uploads require an API key or access token.
    /// </summary>
    public bool RequireAuthentication { get; set; }

    /// <summary>
    /// Gets or sets the chunk size in bytes.
    /// </summary>
    public long ChunkSize { get; set; }
}
