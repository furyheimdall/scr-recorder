# Third-party components

## FFmpeg (separate executable)

SCR Recorder invokes `ffmpeg.exe` and `ffprobe.exe` as separate processes. Neither executable is included in the public Windows ZIP or Git tree. On first use, if no installed pair is found, the app retrieves the following upstream **static GPL** build over HTTPS, verifies the pinned SHA-256 before extraction, and installs the upstream `LICENSE.txt` beside the tools.

- [Pinned upstream monthly release](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-10-31-12-59): `ffmpeg-n8.1.3-27-g8dca1586f4-win64-gpl-8.1.zip` (194,182,300 bytes).
- [Published checksums](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-10-31-12-59/checksums.sha256): `401dffcf14c301082e1fc03b0bc876b92ea676bfc521fc56e80a1537d137034f`.
- [FFmpeg source revision](https://github.com/FFmpeg/FFmpeg/tree/8dca1586f468bfcbb78ae3ed618af1361d9f140a) and [build recipes, patches and dependency references](https://github.com/FFmpeg-Builds/FFmpeg-Builds/tree/5031c6f1082414e53688d39e521849905071070d) are separate repositories. The build repository's “Source code” archive is not a complete archive of FFmpeg and all linked libraries.

The app downloads only the pinned upstream artifact, not an unverified “latest” build. Upstream [retains month-end releases for two years](https://github.com/FFmpeg-Builds/FFmpeg-Builds#release-retention-policy); when the URL expires, an app update with a reviewed pin or a separately installed compatible pair is needed for new installations. Already installed tools work offline.

Before redistributing the binary, verify and provide its corresponding source, including the applicable linked dependency sources, patches and build scripts, under the applicable license terms. See [FFmpeg's licensing guidance](https://ffmpeg.org/legal.html). No codec-patent license is granted by this project.

## NAudio 2.2.1 — MIT

Source: https://github.com/naudio/NAudio/tree/v2.2.1

Copyright 2020 Mark Heath

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## .NET 10

The self-contained build includes the Microsoft .NET runtime and Windows Desktop runtime. Retain the runtime license and third-party notices produced by `dotnet publish`. Sources and notices: https://github.com/dotnet/runtime and https://github.com/dotnet/wpf.
