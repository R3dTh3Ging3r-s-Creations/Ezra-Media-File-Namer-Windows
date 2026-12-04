<p align="center">
<img src="assets/media-file-namer-workshop.webp" width="560" alt="Ezra Media File Namer workshop artwork showing a media sorting cabinet">
</p>

# Ezra Media File Namer

**See what your TV and movie files will be called before you move them.**

Ezra Media File Namer is a portable Windows desktop app that turns a folder of awkward TV and movie filenames into an Emby-style library. The idea is simple: review the destination of every file, fix anything the app got wrong, then copy or move only what you picked. It does not require Emby, an account, an installer, or an internet connection.

[Windows x64 downloads](https://github.com/R3dTh3Ging3r-s-Creations/Ezra-Media-File-Namer-Windows/releases) · [Project page](https://r3dth3ging3rlabs.com/projects/media-file-namer/) · [MIT license](LICENSE)

## Quick start

1. From [Releases](https://github.com/R3dTh3Ging3r-s-Creations/Ezra-Media-File-Namer-Windows/releases), download **Ezra-Media-File-Namer-1.0.0-preview-win-x64.zip**. Use the release's SHA-256 to verify the ZIP: in PowerShell, run `Get-FileHash .\Ezra-Media-File-Namer-1.0.0-preview-win-x64.zip -Algorithm SHA256`. The preview binaries are unsigned, so Windows may show an unknown-publisher warning.
2. Extract the full ZIP to a folder you own, then open **Ezra Media File Namer.exe**. Keep the app in a writable folder; it keeps local settings and transfer logs in the sibling `data` directory.
3. Select an **Input folder** and a different **Output folder**. An optional, read-only **Reference library** helps the app match your existing show, movie, and episode names.
4. Leave **Auto · TV + movies** and **Copy · keep originals** selected for your first run. Choose **Preview names**, then review the **New path** column. Double-click a destination to edit it. Uncheck anything you are not sure about. **Export preview** saves CSV and JSON without touching the media.
5. Choose **Organize selected** and confirm the paths. Use **Open output** afterward. Compare a few results to the preview and make sure they are in the right season or movie folder before pointing your media server at the output.

## What the output looks like

```text
Ready/
  Shows/
    Cedar Lantern (2026)/
      Season 01/
        Cedar Lantern - S01E02.mkv
        Cedar Lantern - S01E02.en.srt
  Movies/
    Copper Harbor (2026)/
      Copper Harbor (2026).mp4
```

TV naming recognizes explicit season and episode numbers such as `S01E02` and `1x02`, combined episode ranges, matching subtitle sidecars, and duplicate versions. Movie naming uses the title and year. Add the output `Shows` and `Movies` folders as separate libraries in Emby if that is where you watch, or use them on their own.

## Copy, verify, and undo

- **Copy** is the default and preserves the source. Copying and moving across volumes verify the resulting bytes with SHA-256. Moving on the same volume uses a filesystem rename.
- The app rechecks paths, source identity and timestamps before transfer. It does not deliberately overwrite an existing destination. It rejects links or junctions in transfer paths.
- **Undo a move.** opens a journal and restores eligible moves only if the destination still matches and the original path is free. It does not undo copies. Keep `data/runs` if you need to retain undo history.
- This is a per-file transaction, not an all-or-nothing batch. If you cancel halfway through, completed files remain, and you can preview again to work through the rest.

## Offline and optional lookup

The app works offline. If you enable **Share show titles with TVmaze for lookup**, it sends parsed show titles, not videos, to TVmaze for missing TV metadata. Local names take precedence, lookups only fill unique exact matches, and movie metadata lookup is not included. The provider's metadata is credited in-app and licensed [CC BY-SA](https://creativecommons.org/licenses/by-sa/4.0/), separate from the application license. [TVmaze API details](https://www.tvmaze.com/api).

## Version and limits

This Windows x64 preview covers **TV, movies and matching subtitles**, not the experimental music organizer. It does not inspect video content, translate absolute-only anime numbering, or guess ambiguous years, episode numbers, or titles. If a destination path exceeds the build's 240-character safety limit, shorten the output root or destination name. Windows ARM64 and clean customer-machine qualification are not part of this release.

The self-contained download includes Microsoft .NET and Windows Desktop runtime components; see [third-party notices](THIRD-PARTY.md). No FFmpeg, MKVToolNix, Chromaprint, or user's library is bundled.

## Command line

From the directory where the portable ZIP is extracted:

```powershell
.\EzraNamer.Cli.exe preview --input 'C:\Media\Inbox' --output 'C:\Media\Ready' --plan '.\preview.json'
.\EzraNamer.Cli.exe apply --plan '.\preview.json' --mode copy
.\EzraNamer.Cli.exe undo --journal '.\data\runs\YOUR-LOG.jsonl'
```

The undo example applies only to a prior operation run with `--mode move`. Use `--help` for file types, reference folders, and the optional online and local catalog switches.

## Build and contribute

Install the .NET 10 SDK on Windows x64. Running the tests does not require a real media library or an API key.

```powershell
dotnet run --project Tests/Tests.csproj
.\build.ps1
```

The self-contained GUI and CLI land in `portable`. If you report a bug, share the app version, the steps, and a made-up filename that reproduces it. Do not attach media or paste private paths and transfer journals. The repository's software and documentation are MIT-licensed; the Labs brand and cover artwork are identified separately in [assets/README.md](assets/README.md).
