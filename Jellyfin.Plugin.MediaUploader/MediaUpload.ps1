<#
.SYNOPSIS
Uploads one or more files to a Jellyfin server through the Media Uploader plugin.

.DESCRIPTION
Uses the plugin's chunked upload API, so files of any size can be uploaded without
loading them into memory, and transient network errors are retried from the last
byte the server confirmed.

.PARAMETER Path
One or more files to upload. Accepts wildcards and pipeline input.

.PARAMETER JellyfinUrl
Base URL of the Jellyfin server, e.g. http://localhost:8096.

.PARAMETER ApiKey
Jellyfin API key or access token. Optional if the administrator turned off
"Require an API key to upload" in the plugin settings.

.EXAMPLE
.\MediaUpload.ps1 -Path 'D:\Movies\film.mkv' -ApiKey $env:JELLYFIN_API_KEY

.EXAMPLE
Get-ChildItem D:\Shows\*.mkv | .\MediaUpload.ps1 -JellyfinUrl http://192.168.1.100:8096 -ApiKey $key
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, ValueFromPipeline = $true, ValueFromPipelineByPropertyName = $true)]
    [Alias('FullName', 'FilePath')]
    [string[]]$Path,

    [string]$JellyfinUrl = 'http://localhost:8096',

    [string]$ApiKey,

    [int]$MaxRetries = 6
)

begin {
    Add-Type -AssemblyName System.Net.Http
    $base = "$($JellyfinUrl.TrimEnd('/'))/Plugins/MediaUploader/Upload/Sessions"
    $client = New-Object System.Net.Http.HttpClient
    $client.Timeout = [TimeSpan]::FromMinutes(30)
    # Modern auth header; the legacy X-Emby-Token header is disabled by default on newer Jellyfin versions.
    if ($ApiKey) {
        $client.DefaultRequestHeaders.TryAddWithoutValidation('Authorization', "MediaBrowser Token=`"$ApiKey`"") | Out-Null
    }
    $failed = 0

    function Invoke-Api([string]$Method, [string]$Url, [System.Net.Http.HttpContent]$Content) {
        $req = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::new($Method)), $Url
        if ($Content) { $req.Content = $Content }
        $resp = $client.SendAsync($req).GetAwaiter().GetResult()
        $body = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $data = $null
        if ($body) { try { $data = $body | ConvertFrom-Json } catch { } }
        [pscustomobject]@{ Status = [int]$resp.StatusCode; Body = $body; Data = $data }
    }

    # Responses may be PascalCase or camelCase depending on server settings.
    function Get-Field($Obj, [string]$Name) {
        $prop = $Obj.PSObject.Properties | Where-Object { $_.Name -ieq $Name } | Select-Object -First 1
        if ($prop) { $prop.Value }
    }

    function Send-File([System.IO.FileInfo]$File) {
        $json = @{ FileName = $File.Name; FileSize = $File.Length } | ConvertTo-Json -Compress
        $r = Invoke-Api 'POST' $base (New-Object System.Net.Http.StringContent $json, ([Text.Encoding]::UTF8), 'application/json')
        if ($r.Status -ne 200) { throw "Could not start upload (HTTP $($r.Status)): $($r.Body)" }

        $id = Get-Field $r.Data 'UploadId'
        $chunkSize = [long](Get-Field $r.Data 'ChunkSize')
        $offset = [long]0
        $buffer = New-Object byte[] $chunkSize
        $stream = [System.IO.File]::OpenRead($File.FullName)
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $attempt = 0
            while ($offset -lt $File.Length) {
                $stream.Position = $offset
                $read = 0
                $want = [Math]::Min($chunkSize, $File.Length - $offset)
                while ($read -lt $want) { $n = $stream.Read($buffer, $read, $want - $read); if ($n -le 0) { break }; $read += $n }

                $content = New-Object System.Net.Http.ByteArrayContent $buffer, 0, $read
                $content.Headers.ContentType = 'application/octet-stream'
                try { $r = Invoke-Api 'PUT' "$base/$id`?offset=$offset" $content } catch { $r = [pscustomobject]@{ Status = 0; Body = $_.Exception.Message; Data = $null } }

                if ($r.Status -eq 200 -or ($r.Status -eq 409 -and $r.Data -and $null -ne (Get-Field $r.Data 'Received'))) {
                    $offset = [long](Get-Field $r.Data 'Received')
                    $attempt = 0
                } elseif (($r.Status -eq 0 -or $r.Status -ge 500 -or $r.Status -eq 400) -and $r.Status -ne 507 -and $attempt -lt $MaxRetries) {
                    $attempt++
                    $wait = [Math]::Min(30, [Math]::Pow(2, $attempt - 1))
                    Write-Warning "$($File.Name): chunk at $offset failed (HTTP $($r.Status)), retry $attempt/$MaxRetries in ${wait}s"
                    Start-Sleep -Seconds $wait
                    $s = Invoke-Api 'GET' "$base/$id" $null
                    if ($s.Status -eq 200) { $offset = [long](Get-Field $s.Data 'Received') }
                } else {
                    throw "Chunk upload failed (HTTP $($r.Status)): $($r.Body)"
                }

                $pct = [int](100 * $offset / $File.Length)
                $mbps = if ($watch.Elapsed.TotalSeconds -gt 0) { '{0:N1} MB/s' -f ($offset / 1MB / $watch.Elapsed.TotalSeconds) } else { '' }
                Write-Progress -Activity "Uploading $($File.Name)" -Status "$pct% ($mbps)" -PercentComplete $pct
            }
        } catch {
            Invoke-Api 'DELETE' "$base/$id" $null | Out-Null
            throw
        } finally {
            $stream.Dispose()
            Write-Progress -Activity "Uploading $($File.Name)" -Completed
        }

        $r = Invoke-Api 'POST' "$base/$id/Complete" $null
        if ($r.Status -ne 200) { throw "Could not finish upload (HTTP $($r.Status)): $($r.Body)" }
        Get-Field $r.Data 'SavedAs'
    }
}

process {
    foreach ($p in $Path) {
        foreach ($item in (Get-Item -Path $p -ErrorAction Stop | Where-Object { -not $_.PSIsContainer })) {
            try {
                $saved = Send-File $item
                Write-Host "Uploaded '$($item.Name)' as '$saved'" -ForegroundColor Green
            } catch {
                $failed++
                Write-Error "Failed to upload '$($item.FullName)': $($_.Exception.Message)"
            }
        }
    }
}

end {
    $client.Dispose()
    if ($failed) { exit 1 }
}
