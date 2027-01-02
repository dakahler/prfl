# Notes for agents

prfl is a sampling profiler with an Avalonia UI. Its main feature is a histogram of how long each individual call to a function took, without changes to the profiled code. [README.md](README.md) describes the features, setup and publishing. This file covers what the code and README don't tell you.

## Where things stand (31 December 2026)

All development so far was on an Apple silicon Mac. **Nobody has used it on Windows yet**, which is the main target. Only the tests have run there, on GitHub, without those that record. The next job is to make Windows recording work.

Tested on macOS: recording, attaching, the UI, all tests, and publishing for `win-x64`, `osx-arm64` and `osx-x64`. The steps of a Windows recording were tested with scripts standing in for `wpr` and for `samply import`.

Never tested:

- Everything specific to Windows: the permission prompt and elevated helper, `wpr` and its recording profile, `samply import` on a `wpr` trace, names from PDB files and Microsoft's symbol server, `tests/workload/build.cmd`, opening a line in Visual Studio, the CPU graph shown while recording, and the UI itself.
- A recording made on Linux, and the Intel Mac build.

Use a physical x64 PC if you can. Windows can't take samples in virtual machines on ARM processors, such as Parallels on an Apple silicon Mac. Everything else can be tested there.

## First session on Windows

You need the .NET 10 SDK and Visual Studio's C++ tools. Run these in PowerShell from the root of the repository:

```powershell
dotnet build
dotnet run --project tests/Prfl.Tests      # without a workload, the recording tests are skipped

# Downloads samply and checks its hash
dotnet publish src/Prfl.App -c Release -r win-x64 --self-contained
$env:SAMPLY_PATH = "$PWD\src\Prfl.App\bin\Release\net10.0\win-x64\publish\samply\samply.exe"

# Records a program with known call durations. Someone has to accept three permission prompts.
$env:PRFL_WORKLOAD = tests\workload\build.cmd
dotnet run --project tests/Prfl.Tests
```

`Recorded_calls_match_known_durations` is the test that matters most. Its limits were chosen on a Mac. If it fails on Windows, find out why before loosening them. To run one test, add `-- -method "*.Name_of_the_test"`.

Then try the published `prfl.exe` by hand: start a program, attach to one, stop early, and answer No to the permission prompt.

## How Windows recording works

`Recorder` picks the implementation: `WprRecording` on Windows, `SamplyRunner` elsewhere. In order, `WprRecording`:

1. Starts `prfl.exe --wpr-helper <pipe> <trace> <rate>` with administrator rights. `Program.Main` hands this to `WprHelper`. The two talk over a named pipe: `start`, then `ready`, then `stop`, then `done`, or `error …`. If the pipe closes early, the helper cancels the recording.
2. Sends `start` and waits for `ready`, then starts the program with normal rights, or finds the process to attach to. With a delay, the program starts first, and `start` is sent after the wait.
3. On stop or exit, has the helper save the trace, then runs `samply import <trace> --save-only --output <file> --pid <id>`.
4. Corrects the start time, because samply writes the time of the import.
5. Adds function names with `ProfileLoader.AddNamesAsync`. This runs `samply load --no-open`, asks its local server for the names, and writes `.syms.json`. macOS recordings use this step too.

If the import fails, the trace is kept and the error says where it is. To test `wpr` without prfl, save `WprHelper.RecordingProfile` as `prfl.wprp` and run this as administrator:

```powershell
wpr -setprofint 1250
wpr -start prfl.wprp!prfl -filemode
wpr -stop trace.etl -skipPdbGen
wpr -resetprofint
```

Where I'd look first if something fails:

- **`wpr -start` rejects the profile.** The XML was written from the documentation and has never been loaded by `wpr`.
- **The rate stays at 1,000 per second.** `-setprofint` may be missing from older versions of `wpr`. The helper then reports `ready-default-rate`.
- **The pipe doesn't connect** between the normal and the elevated process.
- **`samply import` crashes or finds no samples.** See samply issues [#418](https://github.com/mstange/samply/issues/418) and [#348](https://github.com/mstange/samply/issues/348). Both are closed, and should be fixed in 0.13.1.
- **`wpr -start` fails because something else is recording.** The profile uses the session `NT Kernel Logger`, and only one program can have that name. Another profiler, or a helper that was killed, may hold it. `wpr -cancel` only ends recordings that wpr made, which could be someone else's, so ask before running it.
- **samply can't read or delete the trace.** The elevated `wpr` writes it, and samply reads it with normal rights. It should inherit access from the temporary folder.
- **Names are missing.** Check `debugName` and `breakpadId` under `libs` in the recording, and that the PDB is where the program was built.

Known gaps, to fix once recording works:

- **Nothing limits the size of the trace.** It covers every program, with a stack for each sample and thread switch. Show the size while recording, and stop before the disk is full.
- **A helper that's killed leaves the system changed.** Nothing resets the sample rate, and the trace may keep running. If only prfl ends, the pipe closes and the helper cleans up.

samply reads the code of the program it attaches to. If the program has changed that code, macOS kills a samply that has the hardened runtime (exit code 137, “Code Signature Invalid” in its crash report). Notarizing needs that runtime, so `samply.entitlements` has `allow-unsigned-executable-memory`. OrcaSlicer with Bambu's network plugin is an example.

On macOS, `ProfilableCopy` makes copies of apps with the hardened runtime that can be recorded. The copy keeps the mark that macOS gives downloads, and still opens if the original was allowed before. Don't remove that mark, and don't copy the original's entitlements: macOS doesn't start an app that claims some of them without the developer's signature.

The panel shown while recording (`LiveRecording`) asks the system about the program four times a second through `ProcessActivity`. The clock starts when `IRecording.Started` has completed and `ProcessId` is known. Windows may refuse access to a program with administrator rights, and the panel then says so. On Windows it doesn't count programs that the recorded one starts.

With a delay, `DelayedRecording` starts the program on macOS and attaches samply after the wait. `MainViewModel.StopAfterAsync` ends a recording with a fixed time. When attached, samply 0.13.1 only notices that it should stop once per second, so it also gets `--duration`. That alone isn't enough: samply then stops sampling, but waits for the program to end or for a signal.

**Stop recording** asks a program that prfl started on macOS to quit (SIGINT). A second click sends SIGTERM and a third SIGKILL, and samply saves the recording each time. Closing the window while recording asks first (`StopWindow`).

An imported recording has no operating system name, so the Summary tab leaves out that line.

## How views are remembered

`SavedViews` keeps one JSON file for each recording, named after a hash of the recording's size, start and end. `MainViewModel.SaveView` runs every three seconds, when another tab is shown or this one closes, and when the window closes. `OpenAsync` restores the view, so every way of opening a recording does.

There's one `MainViewModel` for all tabs, and it has what the shown tab needs. A `RecordingTab` keeps the loaded recording, its comparison, its message and its `RecordingView`. `ShowTab` saves the view of the tab it leaves and restores the other's, so **anything missing from `RecordingView` is lost when switching tabs**, not only after quitting. After an `await`, the shown tab may be another one. Keep the tab in a variable from before it, as `CompareAsync` and `SaveAs` do. When you add something the user can change, add it to `RecordingView` and to `A_recording_looks_the_same_when_opened_again`. Functions are saved by name, because their numbers can change.

Running the app always uses the real data folder on macOS, even with another `HOME`.

## Time ranges and comparing

- `MainViewModel.Includes` is the one filter for the list, the histogram and the calls. With a time range, calls that ran partly in it keep their real durations, and only sums are cut to the range (`TimeInRange`, and the `range` of `CallTree`, `LineTimes` and `ProfileSummary`). Don't cut the durations themselves: the histogram would show calls that never happened.
- A frame is one round of the main loop, from the start of one to the next. The app calls it a frame for every program, not only games. Selecting one is an ordinary time range, and `SelectedFrame` recognizes it by its exact start and end, so it also works after a view is restored.
- `ProfileComparison` matches functions and threads by name. Both histograms use the same bins, no narrower than the longer of the two sampling intervals, and percentages for heights. Single calls aren't drawn as blocks then, because a percentage isn't a number of blocks.
- The list's **Change** and **Difference** columns take the place of **Max** and **Module** (`ShowComparedColumns`). Saved views have the positions of columns, so add new ones at the end.
- The Summary tab's list of changes ranks by difference times number of calls, and leaves out functions with fewer than 5 calls in either recording. It and the shares cover all threads, like the rest of that tab.
- To see two real recordings compared, run `Real_recordings_can_be_compared` with `PRFL_COMPARE=new.prfl:old.prfl` and `PRFL_SCREENSHOTS`.

## Just my code

`Profile.IsOwnCode` decides what belongs to the program, for this option as well as the timeline's colors, the hot spots and the main loop. Besides the program, it includes `OwnLibraries`: those in its folder or app whose source files are known. Check `MainViewModel.HidesLibraries` and not `JustMyCode`, because without any own code everything would be hidden.

It's a filter for what's listed, like the search, and not part of `Includes`. A library function that was selected before stays selected, with its histogram. In the timeline, `OwnCalls` moves calls up to fill the gaps, so a row isn't `Call.Depth` there. Use `Track.LaneOf`.

## Settings

`AppSettings` keeps what the user chooses in the settings window, in `settings.json`. Use `MainViewModel.SaveFolder` for the recordings folder, not `RecordingsFolder`, which is only the default. prfl's own data, such as `recent.json` and the views, always stays in the folder above that default. What the app remembers by itself belongs in `SavedViews`, including the open tabs.

## Importing

`ProfileLoader.ImportAsync` looks at the content, not the extension, except for `.etl`. samply converts `perf.data` and `.etl`; `PerfScript` converts the text from `perf script` to samply's format. samply 0.13.1 only reads `.etl` on Windows.

- Never tested: importing an `.etl` file, a real VTune result, and names for `perf.data` on the computer that recorded it. That VTune leaves its perf file in the result folder is an assumption: Intel's documentation only says that it runs perf and logs the command in `data.0/perfcmd`.
- VTune can't export single samples. `vtune -report` gives totals, and its timeline report gives averages. Don't make up call durations from those. Its database (`sqlite-db/dicer.db`) may have the samples, but it isn't documented.
- `perf script` text can have lines (`-F +srcline`), which the import ignores.

## Releases

`packaging/release.py publish` makes a GitHub release with a `.dmg` for each kind of Mac and a `.zip` for Windows. [packaging/README.md](packaging/README.md) explains the setup.

- **The repository is meant to be public.** Never commit keys, certificates or profiles, and don't put  account details in files or messages. The script finds certificates and passwords in the keychain.
- **The Windows app should be signed by SignPath Foundation later.** [packaging/README.md](packaging/README.md) has the steps. Keep what it needs: the GitHub build, one product name and version for all our files, only open source components, and a true privacy section. Anything new that contacts a server has to be off by default and listed there.
- `.github/workflows/windows.yml` runs the tests on Windows, without those that record, and then builds the zip. Nobody has tried that zip yet.
- Notarizing and the real `gh` have not been run yet. The rest of `publish` was tested with stand-ins for them.

## The icon

`Assets/make-icons.py` draws it and writes all the files, so change that and not the images. On macOS, `MacDockIcon` sets the Dock icon while the app runs, because a copy made with `dotnet publish` isn't an app bundle. The released app is one, and has its own icon. The Windows icon has not been seen on Windows yet.

## Decisions to keep

- **The app is called prfl**, in lowercase, also at the start of a sentence. It's said “profile”. Only C# namespaces and projects use `Prfl`. It was called CallScope until 1 January 2027, before any release, so there's no support for `.callscope` files. They only need the new extension.
- **samply stays at 0.13.1.** The next release changes the file format.
- **Don't use or bundle `xperf` or the Windows Performance Toolkit.** The Windows ADK license only allows redistributing sample code. This is why recording uses `wpr`.
- **Don't use samply's `--unstable-presymbolicate`.** It keeps one list of inlined functions per function, although the list depends on the address, so calls are credited to the wrong function. `atos` confirmed this.
- **Recordings use the `.prfl` extension**, and **Open…** refuses others. The content is samply's JSON. Files that samply saved itself go through **Import…** (`ProfileLoader.ImportAsync`), which checks them and makes a recording. samply names the symbols of `x.json` `x.syms.json`, but those of `x.json.gz` `x.json.syms.json`.
- **The Code tab shows CPU time by default**, with elapsed time as the other choice.
- **Never open a source file with its default program.** That could run a script. `Editors` always names the editor.
- **Linux is for recording only.** It doesn't need a UI.
- **Licenses must allow commercial use.** prfl itself is MIT. After changing a NuGet package, run `third-party/make-notices.py`. A test checks this.
- **Zooming the histogram must not change its shape.** The vertical scale follows the tallest bar overall, not the tallest in view, and only changes when the user clicks **Fit height**. Bars line up with the time between samples, and only ever split into halves, with an animation. They never get narrower than that time: calls in a crowded bar are told apart by a grid of blocks inside it. If all calls took about as long, the chart shows empty space around them (`Histogram.MinFullBins`), because one bar as wide as the chart doesn't look like a bar.
- **The histogram comes first.** From any view, it should be easy to get to the histogram of the selected function. Choosing a function in the list opens it, except in the **Timeline** and **Code** tabs, which stay open and follow the selection. Double-clicking opens it from the timeline too.

## How calls are worked out

Functions are told apart by name and module. Different ones can share both, such as static functions in C. `ProfileLoader.FindNamesakes` finds those by their start addresses and main source files, and adds the file to the name: `helper (slow.c)`. Don't tell all functions apart by file, because inlined code can come from another one. Functions that are always inlined have no start address, so those with the same name still merge.

`CallReconstructor` treats a function at the same depth in consecutive samples as one call, unless the return address in one of its callers changed. Calls from the same place with no sample in between therefore merge, and very short calls are missed. samply sometimes takes no samples for tens of milliseconds, which can also merge two calls. The README explains these limits to users.

`LineTimes` adds up the samples of a function's calls by line. A caller's line comes from its return address, which samply has already moved back into the call. Symbol files written by samply itself have one entry per function, so their lines are wrong. `ProfileLoader` marks these as `StackEntry.UnreliableLine`, and `RefreshNamesAsync` looks them up again.

On macOS, samply records a program that was started with a relative path, such as `build/game`, with that path, and then can't find its names. When attaching, `ProfileLoader.CompletePaths` puts the full path there before names are looked up.

samply's first CPU time value counts from the start of the thread, not the recording, so the loader sets it to zero.

## Avalonia pitfalls

- `DataGridColumn.Sort` sorts later, not at once. Sorting also deselects the row and selects it again, so bindings see null in between. See `MainViewModel.WhileSorting`.
- Filling a `MenuFlyout` in its `Opening` event leaves it blank. Build a new one on each click.
- A quick second click raises `DoubleTapped` but not `Tapped`.
- Wait for layout before scrolling a `DataGrid` to a row: `Dispatcher.Post` at `Background` priority.
- A `ComboBox` sets its `SelectedItem` to null if the value isn't in its list.
- Compiled bindings are on, and warnings are errors.

## Tests

- Text is taller on Windows, which makes charts shorter and can move them. To see this on a Mac, run `UiTests` with `PRFL_FONT=Avenir`.
- `UiTests` drives the real window without a screen. To see it, set `PRFL_SCREENSHOTS` to a folder and `PRFL_KEEP` to a `.prfl` file. The recording test writes to the path in `PRFL_KEEP`, so don't point it at a recording you want to keep.
- `DoomTests` checks a real recording, `tests/fixtures/doom.prfl`, and so does `A_real_game_can_be_explored`. Its expected values can change when calls are worked out differently. Find out why before updating them. To add a recording, use `tests/fixtures/make.py`, which replaces your home folder in paths, because the repository is meant to be public. Read through the names in it too. Recordings are in Git LFS, so run `git lfs pull` if the tests can't read them.
- **Keep the tests quick.** Only `Recorded_calls_match_known_durations` needs the full workload. For other recordings, pass it `quick`, or stop early. While working, run only the tests that matter, then everything once at the end.
- samply skips samples for 2 to 20 ms now and then, which can merge or shorten calls. `Recorded_calls_match_known_durations` therefore records again, up to three times, if a check fails. Its output says how often it did. If it needs that on most runs, something is wrong.

## Not done yet

- The rest of the Code tab: disassembly (samply's local server offers it at `/asm/v1`), source and disassembly together, and syntax colors (`AvaloniaEdit.TextMate`, MIT).
- A way to get reliable lines from Linux recordings, whose program isn't on the computer with the UI.
- Signing the Windows app, see Releases. Without a signature, Windows shows an unknown publisher in the permission prompt.
- A build for Windows on ARM. samply has no such release, but the x64 version may work there.
- A check of main loop detection on more real programs. It has seen one game, a Mac port of Doom, whose frames are called from deep inside AppKit's event loop (`LoopFinder.WorkInside`).
