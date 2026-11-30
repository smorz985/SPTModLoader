# Third-party notices

SPT Mod Installer is MIT-licensed (see [LICENSE](LICENSE)). The released `SptModInstaller.exe` is a
self-contained single file that also includes the components below, each under its own license. Their
licenses, not this project's, apply to them.

## 7-Zip (`7z.dll`, version 24.07)

- Copyright (C) 1999-2024 Igor Pavlov.
- Website and source code: https://www.7-zip.org/
- License: GNU LGPL 2.1 or later, with the unRAR license restriction for the RAR decompression code, and
  BSD 3-clause licenses for some components. Full text: https://www.7-zip.org/license.txt

unRAR restriction (from the 7-Zip license): the unRAR code may not be used to develop a RAR (WinRAR)
compatible archiver, or to re-create the RAR compression algorithm, which is proprietary.

`7z.dll` is used unmodified as a separate library: SPT Mod Installer extracts it to
`%LOCALAPPDATA%\SptModDownloader\7z-<size>\7z.dll` at runtime and loads it from there, so it can be
replaced with another build of the same 7-Zip version. Its source code is available from the 7-Zip
website above.

## SevenZipExtractor (1.0.19)

- Copyright (c) Eugene Sichkar, Alexander Selishchev and contributors.
- https://github.com/adoconnection/SevenZipExtractor
- License: MIT.

## SharpCompress (1.0.0)

- Copyright (c) Adam Hathcock and contributors.
- https://github.com/adamhathcock/sharpcompress
- License: MIT.

## Windows App SDK (2.7.0) and WinUI 3

- Copyright (c) Microsoft Corporation.
- https://github.com/microsoft/WindowsAppSDK
- License: Microsoft Software License Terms for the Windows App SDK (redistributable runtime), plus the
  third-party notices Microsoft ships with it: https://aka.ms/windowsappsdk/license and
  https://3rdpartysource.microsoft.com

## .NET runtime

- Copyright (c) .NET Foundation and contributors.
- https://github.com/dotnet/runtime
- License: MIT, with third-party notices at
  https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT
