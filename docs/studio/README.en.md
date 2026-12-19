# TheoriaCast Studio control foundation guide (draft)

[日本語](README.md) · [Scope and verification record (Japanese)](readiness.md)

**This exercise requires the unreleased reference candidate's source.** Its steps and expected results serve as a baseline for the migration to new providers and capabilities. The guides and sample cue are public. The Studio distribution format and release date are still open. [Migration mapping and acceptance criteria (Japanese)](aikernel-mapping.md)

Try a scene change without loading an avatar. On a Windows PC, run a cue that turns the background blue, check the color through the API and save the scene as JSON. Restart with the same profile to check that the color was saved. This exercise requires the unreleased reference source.

This exercise controls a scene on your PC. The remote supervision design allows an operator to monitor and stop a show, edit and approve a line on a phone, and receive the broadcast PC's execution result on that phone. This workflow is unimplemented. Speech synthesis, Unity rendering and broadcasting through OBS require a separate production setup.

## Start a local studio

Use an extracted **Studio foundation source** directory containing `TheoriaCast.slnx`, `scripts/Start-Local.ps1` and `scripts/verify_source.py`. You need Windows, .NET SDK 10.0.401, Python 3.11 or later, and access to nuget.org for the first restore.

```powershell
python scripts/verify_source.py
dotnet restore TheoriaCast.slnx --configfile NuGet.Config --locked-mode
dotnet build TheoriaCast.slnx -c Release --no-restore
dotnet run --project src/TheoriaCast.Control -c Release --no-build --no-launch-profile -- --Studio:Profile=tutorial --Studio:Port=0
```

Open the local address printed in the terminal, removing the trailing `/mcp` for the browser. The Japanese setup page shows the running profile, model count and renderer status. An empty model list and a disconnected renderer are expected for this exercise. Leave the terminal open.

![The running setup page shows the tutorial profile, no registered models and no connected renderer.](setup.png)

## Play a cue

Open a second PowerShell in the extracted source directory. The server only accepts connections from the same PC. The `tutorial` profile's connection file holds the local bearer token for that profile's control API and MCP endpoint. Keep it out of logs and shared files.

```powershell
$connection = Get-Content "$env:LOCALAPPDATA/TheoriaCast/profiles/tutorial/connection.json" -Raw | ConvertFrom-Json
$headers = @{ Authorization = "Bearer $($connection.token)" }
$server = $connection.url
$action = '{"id":"sample-blue-stage","label":"Blue stage","steps":[{"operation":"background","text":"#284C70"},{"operation":"wait","durationMs":250}]}'
Invoke-RestMethod "$server/api/actions" -Method Post -Headers $headers -ContentType application/json -Body $action | Out-Null
Invoke-RestMethod "$server/api/actions/sample-blue-stage/play" -Method Post -Headers $headers | Out-Null
```

Check for `completed` and `#284C70`. The color is part of the stored scene, so the API can confirm it without a renderer. [Editable cue JSON](samples/blue-stage.json)

```powershell
$deadline = [DateTime]::UtcNow.AddSeconds(5)
do {
    $state = Invoke-RestMethod "$server/api/snapshot" -Headers $headers
    if ($state.playback.status -eq 'completed') { break }
    Start-Sleep -Milliseconds 100
} while ([DateTime]::UtcNow -lt $deadline)
if ($state.playback.status -ne 'completed') { throw 'Cue did not complete within 5 seconds.' }
$state.playback.status
$state.scene.output.background
```

## Export the scene preset

Save the current scene and write `blue-stage-preset.json` in your Documents folder. This overwrites an existing file of the same name. To keep an earlier export, change the filename in `$destination`. To retrieve the original sequence of steps as well, request `GET /api/actions/sample-blue-stage`.

```powershell
Invoke-RestMethod "$server/api/presets" -Method Post -Headers $headers -ContentType application/json -Body '{"id":"saved-blue","label":"Blue preview"}' | Out-Null
$preset = Invoke-RestMethod "$server/api/actions/saved-blue" -Headers $headers
$destination = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'blue-stage-preset.json'
$preset | ConvertTo-Json -Depth 100 | Set-Content -Encoding UTF8 -LiteralPath $destination
$saved = Get-Content -Raw -LiteralPath $destination | ConvertFrom-Json
$saved.id
$saved.preset.output.background
```

The last two lines should print `saved-blue` and `#284C70` from the exported file. Press Ctrl+C in the server terminal to stop it. To resume, start the same `tutorial` profile, reread its connection file and update `$headers` and `$server`. Retrieve the saved preset with `GET /api/actions/saved-blue`.

## Troubleshooting

- If the browser cannot connect, check the address printed at startup. The assigned port can change.
- If the API returns 401, reload the connection file for the active profile.
- To try a simulated assistant run, run `dotnet run --project examples/TheoriaCast.Assistant.Mock -c Release --no-build --no-restore`. The values `completed: 1` and `confirmed_lines: 1` count a simulated delivery notification. Human approval and audio playback are outside this example.

## Rights and credits

The source and synthetic example use Apache-2.0. Dependencies retain their respective licenses. See the candidate's `LICENSE`, `THIRD_PARTY_NOTICES.txt` and `CONTENT-POLICY.txt`. This exercise has no performers or soundtrack. For a rendered production, credit the actual cast or model and rights holder, the tools and required attribution for generated music, and the video creator according to the assets' terms.

[License for the public sample](../../LICENSE)
