// <copyright file="PluginConfiguration.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace Jellyfin.Plugin.MediaUploader.Configuration;

using MediaBrowser.Model.Plugins;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the target directory path for uploads.
    /// </summary>
    public string UploadPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the chunk size in MiB used by the upload page (1-64).
    /// Lower it if a reverse proxy in front of Jellyfin limits request body size.
    /// </summary>
    public int ChunkSizeMb { get; set; } = 16;

    /// <summary>
    /// Gets or sets a value indicating whether uploads require a valid Jellyfin API key or access token.
    /// When false, anyone who can reach the server can upload files.
    /// </summary>
    public bool RequireAuthentication { get; set; } = true;
}
