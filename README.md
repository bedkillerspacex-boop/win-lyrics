# win-lyrics

Lightweight Windows helper that reads current NetEase CloudMusic (`cloudmusic.exe`) playback status and progress from process memory and outputs JSON lines to `stdout`.

Used as a prebuilt native helper (`win-lyrics.exe`) in AlwaysWin.

## Build

Requires .NET 9 or .NET 10 SDK.

```powershell
dotnet publish win-lyrics.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o publish
```

The standalone single-file executable will be generated at `publish/win-lyrics.exe` (no .NET SDK or Runtime required on target machines).

## License

Licensed under the [MITNC (MIT + No Claude)](./LICENSE) license.
