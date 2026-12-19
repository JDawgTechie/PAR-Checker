![GitHub Release Downloads](https://img.shields.io/github/downloads/JDawgTechie/PAR-Checker/total?color=a855f7&labelColor=1e293b)

# PAR Checker

PAR Checker is a Windows app for creating PAR2 recovery sets, verifying PAR1 and PAR2 sets, and rebuilding damaged or missing files. It can verify and repair multiple recovery sets in one batch.

## Features

- **Over 50× faster repair in testing against QuickPar.** On the same damaged test set, QuickPar took about 2 minutes 50 seconds and PAR Checker took about 2.5 seconds. These were hands-on timings. Results vary with the files, damage, and hardware.
- **Create PAR2 recovery sets.** Choose the amount of recovery data and let the app pick a block size, or specify one yourself.
- **Verify PAR1 and PAR2 sets.** See which files are intact, damaged, or missing and whether enough recovery data is available.
- **Rebuild damaged or missing files.** Repair from the available PAR or PAR2 recovery volumes, then check the reconstructed files before replacing damaged originals.
- **Verify and repair in batches.** Scan a folder or open or drop files from multiple sets. Repair one set, selected sets, or all repairable sets. Each active set shows its own progress alongside overall batch progress.
- **Control verification and repair.** Choose manual or automatic verification, monitor an incomplete set for file changes, enable automatic repair, set CPU usage, and choose what to do with damaged originals and recovery files after repair.
- **Open sets from File Explorer.** Register PAR1 or PAR2 files and send one or more selected files to PAR Checker from the right-click menu.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/JDawgTechie/PAR-Checker/main/docs/images/par-checker.png">
  <source media="(prefers-color-scheme: light)" srcset="https://raw.githubusercontent.com/JDawgTechie/PAR-Checker/main/docs/images/par-checker-light.png">
  <img src="docs/images/par-checker-light.png" alt="PAR Checker showing grouped recovery sets and the files protected by an expanded set">
</picture>

*Example batch with one set ready to repair and another already verified.*

## Download

Get the Windows x64 ZIP from the [Releases page](https://github.com/JDawgTechie/PAR-Checker/releases/latest).

| Build | Runtime |
| --- | --- |
| Self-contained | Includes .NET. No separate runtime installation is needed. |
| Requires .NET 10 | Smaller download. Requires the [.NET 10 Windows Desktop Runtime for x64](https://dotnet.microsoft.com/download/dotnet/10.0). |

Extract the ZIP and open `PAR Checker.exe`. The release includes `SHA256SUMS.txt` for verifying the ZIPs.

## Usage

1. Use **Open** or drag and drop one or more PAR files. To find all sets in a folder, paste its path into **Data Folder** or click **Browse**.
2. PAR Checker checks sets as they load by default. To check manually, turn off automatic verification in **Settings** and click **Verify**. To rescan a folder after adding recovery files, clear the row selection and click **Verify**.
3. Use the arrow beside a set to see its protected files. Click **Repair** to rebuild a repairable set. To repair several sets, select their group rows with Ctrl or Shift, then click **Repair All**. With no selection, **Repair All** processes every repairable set. Damaged originals are kept as `.damaged` backups by default.
4. To make a recovery set, click **Create PAR2**, select the files to protect, and save the set alongside those files or in a parent folder. Choose the recovery percentage and optionally set a block size.
5. To open sets from Explorer, register the file types under **Settings → Explorer Integration**. Right-click one or more PAR files and choose **PAR Checker**. On Windows 11, look under **Show more options**.

## Requirements

### Requirements to run the application

- A 64-bit Windows PC running a [version of Windows supported by .NET 10](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions).
- For the **Requires .NET 10** build, install the [.NET 10 Windows Desktop Runtime for x64](https://dotnet.microsoft.com/download/dotnet/10.0). The **Self-contained** build includes the runtime.
- Enough free disk space for reconstructed files and any retained backups.

### Requirements to build the application

- Windows with [Visual Studio 2026](https://visualstudio.microsoft.com/) and the **.NET desktop development** workload.
- The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

## Build from source

Open `PAR Checker.slnx` and build in **Release**. The Windows x64 executable that requires .NET 10 appears in `PAR Checker/bin/Release`, alongside the Explorer helper notices.

The project uses the included x64 Explorer helper. To rebuild that helper separately, run `PAR Checker/Explorer/BuildExplorer.ps1` with the path to the Windows x64 Clang C++ compiler from MSYS2 CLANG64.

## Licenses

PAR Checker is licensed under the [MIT License](LICENSE). See the [Explorer helper notices](PAR%20Checker/Explorer/Explorer-Licenses.txt) for the bundled runtime licenses. The PAR2 file format is described in the [Parchive specification](https://parchive.sourceforge.net/docs/specifications/parity-volume-spec/article-spec.html).
