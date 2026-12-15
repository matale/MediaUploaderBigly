# Media Uploader Plugin for Jellyfin

A plugin for Jellyfin media server that allows uploading media files directly via a web interface.

## Overview

This plugin provides two main functionalities:

1.  API endpoints to upload files programmatically: a chunked, resumable upload API for files of any size, and a simple multipart endpoint (`/Plugins/MediaUploader/Upload`).
2.  A simple, standalone web page accessible via a direct link, allowing users (including non-admins) to upload files using their personal Jellyfin API Key.

The target directory for uploads must be configured in the plugin settings.

## Features

* **Large files:** uploads are sent in chunks (16 MiB by default), so there is no practical size limit and they work behind reverse proxies that cap request size.
* **Resumable:** a dropped connection is retried automatically; a paused or interrupted upload continues where it stopped, even after reloading the page (re-add the same file).
* **Multiple files:** select several files or drag & drop them; they are uploaded one after another with per-file and overall progress, speed and time left.
* **Safe writes:** files are written to a hidden temporary folder and only appear under their real name once complete; existing files are never overwritten (a duplicate becomes `name (1).ext`).
* Requires a valid Jellyfin API key or access token for every upload by default; administrators can make the key optional.
* Standalone HTML upload page accessible via a direct link.
* Configurable target directory and chunk size via the admin dashboard.
* Option to save API Key in the browser's local storage (use with caution).

## What's new

### Large, resumable and multi-file uploads

**Uploading**
* **Any file size:** the upload page sends files in chunks (16 MiB by default, adjustable from 1 to 64 MiB) instead of one huge request. The old 10 GB limit no longer applies, and uploads work behind reverse proxies that cap request size (nginx, Cloudflare).
* **Resume after interruptions:** a failed chunk is retried automatically with increasing delays. **Pause** stops an upload and **Start Upload** continues it from the last byte the server confirmed. This also works after reloading the page: add the same file again.
* **Several files at once:** select multiple files or drag & drop them. Each file has its own progress bar, and the page shows overall progress, speed and time left. Remove a queued file with ✕; doing so for a paused file also deletes its partial data on the server.
* The simple `POST /Plugins/MediaUploader/Upload` endpoint now accepts several files in one request.

**Safer file handling**
* Files are written to a hidden `.mediauploader-tmp` folder inside the upload path and appear under their real name only once complete, so library scans never pick up half-uploaded files.
* **Existing files are no longer overwritten.** A file with the same name is saved as `name (1).ext`, `name (2).ext`, and so on.
* Folder parts and `..` in file names are stripped, so files always land in the upload folder.
* The server refuses an upload up front (HTTP 507) if the disk does not have room for it.
* Unfinished uploads are deleted automatically after 2 days without activity.

**Security**
* **Uploads now require a valid API key or access token by default.** Previously the upload endpoint accepted requests from anyone who could reach the server. Admins can make the key optional with the new **Require an API key to upload** setting.
* The upload page and script send the key as `Authorization: MediaBrowser Token="…"`. Newer Jellyfin versions (for example 12.x) disable the old `X-Emby-Token` header by default, so uploads would otherwise be rejected there.

**Settings**
* New **Upload Chunk Size (MiB)** and **Require an API key to upload** options on the plugin settings page.

**PowerShell script (`MediaUpload.ps1`)**
* Rewritten to use the chunked API: uploads several files (wildcards and pipeline input work), streams from disk instead of loading whole files into memory, and retries on network errors.
* The API key is now a parameter (optional if the server does not require one). The previous version had an API key written into the script; if that key was ever real, revoke it, because it remains in the git history.

**New API endpoints:** `/Plugins/MediaUploader/Upload/Sessions` (create, chunk, status, complete, cancel) and the public `/Plugins/MediaUploader/Upload/Settings`. See [API](#api).

#### Upgrade notes
* Users of the upload page or script without a key will get "Unauthorized" until they enter one, or until an admin turns off **Require an API key to upload**.
* Your own scripts that call `/Upload` must send a key (unless the setting is off), and should use the `Authorization` header shown above rather than `X-Emby-Token`.
* Uploads with a name that already exists are now saved under a new name instead of replacing the existing file.

## Installation

**Recommended Method: Using Plugin Repository**

1.  Navigate to your Jellyfin Dashboard.
2.  Go to **Plugins** in the sidebar, then click on the **Repositories** tab.
3.  Click the **+** button to add a new repository.
4.  Enter a **Name** for the repository (e.g., "Media Uploader Repo").
5.  Enter the **Repository URL**:
    ```
    https://raw.githubusercontent.com/matale/MediaUploaderBigly/refs/heads/main/manifest.json
    ```
6.  Click **Save**.
7.  Go back to the **Catalog** tab within Plugins.
8.  You might need to click the **Refresh** button (top right) for the server to fetch the new repository data.
9.  Find **"Media Uploader"** in the catalog.
10. Click **Install**.
11. Restart your Jellyfin server when prompted.

**Fallback Method: Manual Installation**

*If the repository method fails or you prefer manual installation:*

1.  Download the `Jellyfin.Plugin.MediaUploader_x.x.x.x.zip` file from the [Plugin Releases Page](https://github.com/matale/MediaUploaderBigly/releases).
2.  **Stop** your Jellyfin server.
3.  Create a folder named `Jellyfin.Plugin.MediaUploader` inside your server's `plugins` directory.
    * **Common Plugin Directory Locations:**
        * **Windows:** `C:\ProgramData\Jellyfin\Server\plugins`
        * **Linux (Package):** `/var/lib/jellyfin/plugins`
        * **Linux (Docker):** Typically mapped to `/config/plugins` inside the container.
4.  Extract the **contents** of the downloaded ZIP file directly into the newly created `Jellyfin.Plugin.MediaUploader` folder. (Do not put the ZIP file itself there, and do not have an extra nested folder inside).
5.  **Start** your Jellyfin server. The plugin should now be loaded.

## Configuration

After installing the plugin and restarting Jellyfin:

1.  Navigate to your Jellyfin Dashboard.
2.  Go to **Plugins** in the sidebar.
3.  Find **"Media Uploader"** in the list (under "Installed") and click on it (or the settings/three-dot icon next to it).
4.  **Set the Target Upload Path:** You **must** enter the full path to a directory on your server where you want uploaded files to be saved (e.g., `/srv/jellyfin/uploads` or `D:\Media\Uploads`).
    * **Crucially:** Ensure the user account running the Jellyfin server process has **write permissions** for this directory! This field is mandatory.
5.  *(Optional)* **Upload Chunk Size (MiB):** default 16. If Jellyfin sits behind a reverse proxy, each chunk must fit its request body limit (nginx `client_max_body_size`, Cloudflare's 100 MB). Range 1–64.
6.  *(Optional)* **Require an API key to upload:** on by default. If you turn it off, **anyone who can reach the server can upload files** to the target path, and the upload page stops asking for a key. Only do this on a trusted private network.
7.  Click **Save**.
8.  On the same settings page, you will find the direct link to the standalone upload page.

## Usage (Direct Upload Page)

1.  Obtain the link to the **Direct Upload Page** from the plugin's configuration page in the Jellyfin Dashboard. Bookmark this link for easy access.
2.  **Generate an API Key:** If you don't have one, go to your Jellyfin user profile (click your profile icon top right) &rarr; Settings &rarr; API Keys &rarr; Click the '+' icon to create a new key. Give it a name (e.g., "MediaUpload Key") and copy the generated key. **Keep this key secure!**
3.  **Open the Upload Page:** Navigate to the bookmarked link.
4.  **Enter API Key:** Paste your generated API Key into the input field. (If the administrator made the key optional, the field is marked "(optional)" and can be left empty.) You can optionally check the box to save the key in your browser's local storage for next time.
    * <span style="color:red;">**Security Warning:**</span> Saving API Keys in local storage is less secure. Only use this feature in trusted environments on private computers. For higher security, use a password manager and paste the key each time.
5.  **Select Files:** Click the drop area to choose one or more files, or drag & drop them onto it. Remove a queued file with ✕.
6.  **Start Upload:** Click "Start Upload". Each file shows its own progress; the line below the list shows overall progress, speed and time left.
7.  **Pause / resume:** "Pause" stops after the current request; "Start Upload" continues from where each file stopped. After a page reload, add the same file again and it resumes. Partial uploads that are not resumed are deleted by the server after 2 days.
8.  Uploaded files are saved to the directory configured by the administrator.

## Usage (PowerShell script)

`Jellyfin.Plugin.MediaUploader/MediaUpload.ps1` uploads one or more files through the chunked API, streaming from disk and retrying on network errors:

```powershell
.\MediaUpload.ps1 -Path 'D:\Moviesilm.mkv','D:\Moviesilm.en.srt' -JellyfinUrl http://localhost:8096 -ApiKey $env:JELLYFIN_API_KEY
Get-ChildItem D:\Shows\*.mkv | .\MediaUpload.ps1 -ApiKey $env:JELLYFIN_API_KEY
```

`-ApiKey` can be left out if the server does not require a key.

## API

Upload endpoints require authentication unless the administrator turned off **Require an API key to upload**. The page and `GET /Plugins/MediaUploader/Upload/Settings` (returns `RequireAuthentication` and `ChunkSize`) are always public. Send `Authorization: MediaBrowser Token="<api key>"` (newer Jellyfin versions disable the legacy `X-Emby-Token` header by default).

**Chunked upload (recommended, any file size):**

| Method & path | Purpose |
|---|---|
| `POST /Plugins/MediaUploader/Upload/Sessions` with JSON `{"FileName": "film.mkv", "FileSize": 123456789}` | Start a session. Returns `UploadId`, `ChunkSize`, `Received`. `507` if the disk does not have room for the file. |
| `PUT /Plugins/MediaUploader/Upload/Sessions/{id}?offset=N` with the raw bytes as body | Append a chunk (at most `ChunkSize`, hard limit 64 MiB). `offset` must equal `Received`; otherwise `409` returns the current state so the client can continue from there. An interrupted chunk is discarded and can be resent. |
| `GET /Plugins/MediaUploader/Upload/Sessions/{id}` | Current state, e.g. to resume. |
| `POST /Plugins/MediaUploader/Upload/Sessions/{id}/Complete` | Move the file into the upload folder. `SavedAs` holds the final name. |
| `DELETE /Plugins/MediaUploader/Upload/Sessions/{id}` | Cancel and delete partial data. |

**Simple upload:** `POST /Plugins/MediaUploader/Upload` as `multipart/form-data` with one or more files (any field name). Limited to 10 GB per request and not resumable.

## Building from Source (Optional)

If you want to build the plugin yourself:

1.  **Prerequisites:**
    * .NET 8 SDK ([https://dotnet.microsoft.com/download/dotnet/8.0](https://dotnet.microsoft.com/download/dotnet/8.0)). `global.json` pins the 8.0 SDK; with only a newer SDK installed, see [Local testing](#local-testing).
    * Git
2.  **Clone the repository:**
    ```powershell
    git clone https://github.com/matale/MediaUploaderBigly.git
    cd MediaUploaderBigly
    ```
3.  **Build:**
    ```powershell
    dotnet publish Jellyfin.Plugin.MediaUploader/Jellyfin.Plugin.MediaUploader.csproj --configuration Release --output publish
    ```
    The plugin is `publish\Jellyfin.Plugin.MediaUploader.dll`. It is the only file Jellyfin needs; the other DLLs in `publish` are libraries Jellyfin already provides.
4.  **Install:** Follow the **Manual Installation** steps under [Installation](#installation), copying `Jellyfin.Plugin.MediaUploader.dll` into the plugin folder.

## Publishing a release

Releases are built by GitHub Actions ([`.github/workflows/release.yml`](.github/workflows/release.yml)). Push a tag of the form `vX.Y.Z`:

```powershell
git tag v1.2.0
git push origin v1.2.0
```

The workflow then:

1.  Builds the plugin with .NET 8 and sets its version from the tag (`v1.2.0` becomes `1.2.0.0`, the version Jellyfin shows).
2.  Zips the DLL as `Jellyfin.Plugin.MediaUploader_1.2.0.0.zip`.
3.  Creates a release on the [Releases page](https://github.com/matale/MediaUploaderBigly/releases) with the zip attached. The release notes list the zip's MD5 checksum and the changes since the previous release.

To offer the new version through the plugin repository, add an entry to the `versions` list in [`manifest.json`](manifest.json) with the new `version`, a `changelog`, the release zip's download URL as `sourceUrl`, the MD5 checksum from the release notes as `checksum`, and a `timestamp`, then commit it to `main`.

A tag that does not look like `vX.Y.Z` fails the workflow without creating a release. If a run fails, delete the tag (`git push origin :refs/tags/v1.2.0` and `git tag -d v1.2.0`), fix the problem and push the tag again.

## Contributing

Pull requests are welcome. For major changes, please open an issue first to discuss what you would like to change.

## License

This plugin is licensed under the [GPLv3](LICENSE).

## Local testing

With only a newer .NET SDK installed, build a copy of the repository without `global.json` (it pins the 8.0 SDK), e.g. `dotnet build -c Release`. To test against a real server without touching your own setup, start Jellyfin with throwaway folders and a spare port (set `InternalHttpPort` in `<configdir>\network.xml` first), drop the built DLL into `<datadir>\plugins\MediaUploader\`, then complete the setup wizard and set the upload path:

```powershell
& 'C:\Program Files\Jellyfin\Server\jellyfin.exe' --datadir .\jf\data --configdir .\jf\config --cachedir .\jf\cache --logdir .\jf\log --nowebclient
```
