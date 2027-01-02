# prfl

prfl (say “profile”) shows how long each call to a function took, as a histogram and as a list, without any changes to your code. It records with [samply](https://github.com/mstange/samply), a free sampling profiler, and works out the individual calls from the samples.

The app runs on Windows and macOS. It also opens recordings made on Linux.

![prfl showing a histogram of 597 calls to D_RunFrame, most of them about 8 ms long, with one call selected. Below it are each call's duration over time and a list of calls, and on the left the functions and the call stack.](docs/screenshot.png)

*The frames of [MetalDoom](https://github.com/erhansavas/MetalDoom), a Mac port of Doom. Each block in the histogram is one frame.*

## Download

Get the latest version from [Releases](https://github.com/dakahler/prfl/releases). Nothing else needs to be installed.

- **Windows 10 and 11:** unzip the whole folder, then run `prfl.exe`.
- **macOS 14 or later:** open the `.dmg` and drag prfl to Applications.

### Uninstall

Delete the prfl folder or app. To remove your recordings, settings and copies of apps too, delete this folder:

- Windows: `%LOCALAPPDATA%\prfl`
- macOS: `~/Library/Application Support/prfl`

If you chose another folder for recordings in the settings, delete those separately.

## Set up

These steps are for running from source. A [downloaded copy](#download) already includes .NET and samply, so it needs no setup.

1. Install the .NET 10 SDK.
2. Install [samply 0.13.1](https://github.com/mstange/samply/releases/tag/samply-v0.13.1). prfl looks for it next to the app, on your `PATH` and in `~/.cargo/bin`. You can also set `SAMPLY_PATH`.
3. Build prfl with `./build.sh` on a Mac, or `build.cmd` on Windows.
4. Start it with `./run.sh` or `run.cmd`. Add the path of a recording to open it. After changing the code, build again first.

Build your program with debug information (a PDB on Windows, `-g` elsewhere). Otherwise you see addresses instead of function names.

To attach to a running process on macOS, samply has to be signed first. A published copy of prfl doesn't need this. Run this once, from the root of the repository and with the path of your samply:

```sh
codesign --force --options runtime --sign - --entitlements src/Prfl.App/samply.entitlements ~/.cargo/bin/samply
```

`samply setup` does nearly the same, but macOS then stops samply when you attach to a program that changes its own code, as some plugins and copy protection do. macOS may also ask for permission when you attach.

### Recording on Windows

prfl records with `wpr`, which is part of Windows 10 and 11, and uses samply to read the result. Windows asks for administrator permission each time you record. Only the recorder gets it: your program starts with normal rights.

- While recording, Windows collects samples from every program, and prfl keeps only yours. Long recordings can need several gigabytes of temporary space.
- **Stop recording** leaves your program running.
- Only one `wpr` recording can run at a time.
- Virtual machines on ARM processors can't take samples, so most calls will be missing. This includes Parallels on a Mac with Apple silicon. It's [a limit of Windows](https://learn.microsoft.com/visualstudio/profiling/troubleshoot-profiler-errors).

### Function names on macOS

prfl uses Apple's `atos` tool to name functions in macOS itself, and Xcode's decoder to make Swift names readable. Both need Xcode or its command line tools (`xcode-select --install`).

The names of macOS functions are saved with each new recording. Older recordings, and ones made outside the app, only get them on a Mac with the same version of macOS.

### Protected apps on macOS

Most downloaded Mac apps use Apple's hardened runtime, which stops profilers from recording them. prfl marks these as "Protected" in the process list. Development builds of your own programs usually aren't protected.

For other apps, prfl can make a copy without the hardened runtime:

1. Select the app in the process list, then quit it. Many apps can't be open twice.
2. Click **Open a copy**. prfl copies the app, signs the copy again, opens it and selects it in the list.
3. Click **Start recording**.

The original app isn't changed. The copy may ask for permissions again, and features that depend on the original signature, such as iCloud or saved passwords, may not work in it. It usually shares settings and documents with the original. Apps that check their own signature won't start, and apps that come with macOS can't be copied. Functions show as addresses if the app was shipped without symbols.

Copies stay in `~/Library/Application Support/prfl/Copies` until you delete them.

To record a release build of your own app, you can also sign it with the `com.apple.security.get-task-allow` entitlement. Don't ship that build: Apple doesn't notarize it.

### Start and stop by itself

Two boxes in the recording window take a time in seconds. Leave them empty to record right away, until the program ends or you stop it.

- **Seconds to wait before recording:** the program runs normally until then, so you can skip its startup or get it ready. prfl shows how much time is left, and **Cancel** stops without saving anything.
- **Seconds to record:** the recording then stops as if you had chosen **Stop recording**. On macOS, this also asks a program that prfl started to quit. Use the same time for recordings that you want to [compare](#compare-two-recordings).

On Windows, the wait begins after you've given permission. On macOS, prfl attaches to the program after the wait, so the [setup for attaching](#set-up) applies, and other programs that it runs aren't recorded.

### While recording

prfl shows the time, a graph of the program's CPU use over the last minute, its memory and its number of threads. 100% CPU means one core is fully busy, so a program with several busy threads can go above that. On macOS, this includes other programs that a program you start runs. If another recording is open, you can keep exploring it.

## Save and open recordings

New recordings are saved automatically, and **Open…** starts in the folder that holds them. You can choose another one in the [settings](#settings). The usual one is:

- macOS: `~/Library/Application Support/prfl/Recordings`
- Windows: `%LOCALAPPDATA%\prfl\Recordings`

Each recording opens in its own tab at the top, including new ones you make. Opening one that's open already goes to its tab. Close a tab with its **×**, a middle click, or Ctrl+W (Cmd+W on a Mac). Ctrl+Tab goes to the next one. To have the same tabs again the next time you start prfl, turn that on in the [settings](#settings).

While no recording is open, the start page lists your recent recordings. Click one to open it. You can also start a recording or import a profile from there.

**Recent** lists the last 10 recordings you recorded, opened or saved, wherever they are. Clearing the list doesn't delete them.

A recording opens the way you left it: the same tab, selection, filters, zoom, sorting and scroll position. This works however you open it, and also after renaming, moving or copying the file. prfl keeps this for the last 500 recordings with its settings. The size of the window and its panels is remembered too, and is the same for all recordings.

Use **Save as…** to keep a copy somewhere else. Each recording is two files, such as `app.prfl` and `app.syms.json`. The second holds the function names, so keep them together. prfl never deletes recordings, so clear out this folder from time to time.

### Settings

The button at the top right, or Ctrl+, (Cmd+, on a Mac), opens the settings. Changes apply right away.

- **Recordings folder:** where new recordings and imported profiles are saved. Recordings you already have stay where they are.
- **Samples per second:** the rate for new recordings, unless you choose another for one.
- **Appearance:** light, dark, or the same as your system.
- **Open the same tabs again when prfl starts:** off by default.

### Import profiles from other tools

**Open…** only shows `.prfl` files. For anything else, choose **Import…** or drop the file on the window. prfl makes a recording in the `Recordings` folder and leaves the original alone.

| Source | What to import | Notes |
| --- | --- | --- |
| samply | `.json` or `.json.gz` | Keep the `.syms.json` file next to it, so that the function names come along. |
| Linux perf, as text | The output of `perf script` | The best choice for another computer, because it includes the function names. See [Record on Linux](#record-on-linux). |
| Linux perf | `perf.data` | It contains no function names, so functions only have names if the same programs are on this computer. |
| Windows traces | `.etl` | Only on Windows. The trace needs CPU samples with stacks, as in the CPU usage profile of Windows Performance Recorder. It covers every program, so use the thread menu to pick one. |
| VTune | The result folder, dropped on the window, or the `.vtune` file in it | Only if VTune recorded with Linux perf, which it does when its own driver isn't installed. |

prfl needs the time and stack of every sample to work out how long calls took. VTune's reports only have totals, so other VTune results can't be imported.

## Read the summary

The **Summary** tab shows basic facts about the recording, its busiest threads and its hot spots. Click a hot spot to see its histogram. The summary always covers all threads, but only the [time range](#look-at-part-of-a-recording) you've selected.

- **Hot spots in your program** counts library code toward the function of yours that called it.
- **Hot spots in all code** counts only the time in each function itself.
- **CPU time** leaves out waiting, and **Elapsed** includes it. A function with little CPU time but a lot of elapsed time is mostly waiting.

## Explore the timeline

A new recording opens in the **Timeline** tab. It shows every call as a block, with its caller above it and the functions it called below.

- **Get to a histogram:** double-click a block, a function in the list, or a call in the list of calls. You can also click one to select it, then choose **Show histogram**.
- **Zoom and move:** scroll or pinch to zoom, and drag to move. Scroll sideways, or hold Shift and scroll, to move through time. Hold Alt and scroll to move up or down.
- **Find a function:** click it in the list or double-click it in the call stack. The timeline jumps to one of its calls: one that ran during the selected call if there is one, or else the longest in view, or else the nearest.
- **Find a call:** select it in the list of calls to jump to it.
- **Hide a thread's calls:** click its name.

When zoomed out, calls narrower than a pixel share one block.

### Just my code

Choose **Just my code** at the top to hide functions of the operating system and other libraries. This affects the list of functions, the timeline, the call stack and the hot spots in the summary.

- **Durations don't change.** A function still takes as long as it did, including the libraries it called. In the call stack, that time counts toward the function of yours that called them.
- **Callbacks stay connected.** If a library calls back into your program, your function appears right below the one of yours that called the library.
- **What counts as yours:** the program itself, and libraries in its folder or app if prfl knows their source files. Library code that the compiler put into your program, such as C++ templates, counts as yours too. The same rule decides the colors in the timeline.

The timeline then leaves out threads that only ran library code. Some imported recordings don't say which program they're of, and the option isn't available for those.

### Look at part of a recording

Drag along the time scale at the top of the timeline to select a range of time. All views then only show that part: the list of functions, the histogram, the calls, the call stack, the code and the summary. Or zoom in and choose **Show only this time**.

- **Change it:** drag one of its ends, or drag somewhere else to select another.
- **Show everything again:** click the time scale, or the **×** next to the range at the top right, which you can see from every tab.

Calls that ran partly in the range are included and marked. They keep their full duration, so the histogram never shows durations that didn't happen. Times that are added up, such as totals and the call stack, only count what's in the range.

### Main loop

Dotted lines mark the start of each frame, which is one round of the program's main loop. They appear once you've zoomed in far enough to tell them apart.

prfl guesses the loop by looking for a call that runs for much of the recording and keeps calling the same function throughout. If it picks several, it prefers the one that uses the most CPU time, and the main thread. If that's a system function that waits for events, as in most Mac apps, prfl marks the function of your program that it calls for each frame. If the guess is wrong, use the menu next to **Mark main loop** to choose another one or the selected function. Clear the checkbox to hide the lines.

To look at a single frame, double-click it on the time scale or choose **Select one frame**, which takes the one with the selected call, or else the one in the middle. All views then [only show that time](#look-at-part-of-a-recording). The arrows at the top right go to the previous and next frame from any tab. To look at the slowest frame, for example, select the longest call of the function that draws one, then choose **Select one frame** in the timeline.

## Explore the histogram

- **Zoom:** scroll or pinch. Double-click a bar to zoom to it. When zoomed in, drag to move. You can also scroll sideways, or hold Shift and scroll.
- **Bar width:** zooming keeps the same bars, at the same height. If the durations cover a wide range, each bar splits in half as you zoom in, until bars are as wide as the time between samples. They never get narrower than that, because finer detail would only be an effect of sampling.
- **Fit height:** makes the bars in view as tall as possible, which helps with rare slow calls next to many quick ones. The height then stays put until you click again or reset the zoom.
- **See single calls:** when there's enough room, each bar is divided into one block per call. Zoom in if a bar has many calls. Click a block to select that call in the list and the chart below. Selecting a call there that's out of view moves the histogram to it, zooming out if needed to show other calls around it.
- **Scale:** choose **Logarithmic** to spread out short calls when a few calls are much longer than the rest.
- **Filter:** click a bar to show only its calls in the other chart, the list and the call stack, or drag along the axis to choose a range. When everything is in view, you can also drag across the bars. Click the bar again, or an empty space, to show all calls.

## Compare two recordings

To see what a change did, open the newer recording, choose **Compare with** at the top right and pick the older one, the baseline. Select a function to see both of its histograms in one chart: bars for the open recording, and an outline for the baseline. The numbers above the chart show what they were and how much they changed.

- **Heights are percentages of all calls**, because one recording can have many more calls than the other.
- **Find what changed:** the list of functions gets two columns. **Change** is the change of the average. **Difference** is how far apart the two histograms are: how much the calls would have to change, on average, to turn one into the other. It also finds functions where some calls got slower and others faster, so that the average stayed the same. Click a column to sort by it.
- **Start from the summary:** the **Summary** tab lists the functions of your program that changed most, and shows the earlier values next to the other numbers. On the bars, a line marks the earlier share. A share can also change because something else got faster or slower.
- **Small differences** are normal between two recordings of the same program, above all for functions with few calls.

Functions are matched by name, so one that was renamed counts as new, and one that's only in the baseline isn't listed. Threads are matched by name too. A selected time range only applies to the open recording. The calls, the call stack and the code are always those of the open recording. To look at the other one, choose **Swap the two recordings** in the same menu, or open it in another tab.

## See the time on each line

The **Code** tab shows the selected function's source file, with the time spent on each line. It stays open while you select other functions.

- **Self** is time spent on the line itself. **Total** also includes the functions that the line called.
- The percentages are shares of the function's time in the calls shown. Select a call, or filter with the histogram, to see only those calls. Hover over the percentages to see times and the number of samples.
- **CPU time** leaves out waiting. Choose **Elapsed time** to include it.
- **Double-click a line** to open it in Visual Studio Code, Visual Studio or a plain text editor.

If the source file isn't where it was when the program was built, choose **Find file…**. prfl remembers the folder, so other files from the same build are found too.

Lines need debug information: build with `-g`, or `/Zi` with Visual C++, and keep the PDB or dSYM file. In optimized builds, the compiler mixes instructions from nearby lines, so times can be off by a few lines.

Recordings made with samply's `--unstable-presymbolicate` have unreliable line numbers. This includes recordings made on Linux as described below, and ones from older versions of prfl. **Look up lines again** fixes them if the program is still on this computer and hasn't changed.

## Export to CSV

**Export CSV…** saves the calls of the selected function, as shown in the list. If no function is selected, it saves the list of functions instead. Both follow the filters you've set.

## Read the call stack

The **Call stack** panel at the bottom left highlights the selected function. Its callers are above it, and the functions it called are below it, marked **Called by** and **Calls**. With a call selected, the panel covers only that call. Otherwise it combines all the calls shown.

- **Time** includes the functions called from there, and **Self** leaves them out. **Share** is the part of the selected calls' time.
- Click an arrow to show or hide what a function called. Double-click a function to select it.

Like the durations, these times are estimates from samples. Functions that ran too briefly to be sampled don't appear.

## Record on Linux

```sh
samply record --save-only --unstable-presymbolicate -r 8000 -o profile.json -- ./your-app
```

Copy both `profile.json` and `profile.syms.json` to the same folder on your computer, then choose **Import…** and pick `profile.json`. Or use perf:

```sh
perf record -F 8000 -e cpu-clock --call-graph dwarf -o perf.data -- ./your-app
perf script -i perf.data -F +pid > profile.txt
```

Then import `profile.txt`. If your program was built with frame pointers, `--call-graph fp` makes much smaller files. The **Code** tab can't show lines for these.

Both tools only sample running threads, so calls that sleep or block may be timed less accurately.

## How accurate is it?

Durations are estimates. Each one can be off by about one sampling interval, which is 0.125 ms at 8,000 samples per second.

- **Very short calls are missed.** A call shorter than the interval is only seen if a sample happens to land in it.
- **Back-to-back calls can look like one long call.** This happens when the same line calls the function again before another sample lands outside it. Calls from different places in the code are told apart by their return address.
- **Pauses in sampling can hide the gap between calls.** samply occasionally takes no samples for tens of milliseconds, especially on a busy computer. If the same function is running before and after, it can look like one long call.
- **Calls cut off by the start or end of the recording** are included and marked, so their real duration is longer.

## Publish

```sh
dotnet publish src/Prfl.App -c Release -r win-x64 --self-contained
```

Use `osx-arm64` or `osx-x64` instead for a Mac. This downloads samply 0.13.1, checks it against a known hash, and puts it in a `samply` folder in the published app with its licenses. Add `-p:BundleSamply=false` to leave it out.

Publish the Mac versions on a Mac, because samply has to be signed there to attach to running processes. That signature is only for local use.

To make versions for other people, with signatures and a GitHub release, see [packaging/README.md](packaging/README.md).

To change the samply version, edit `src/Prfl.App/Samply.targets` and run `third-party/samply/make-notices.py` again.

The `licenses` folder in the published app holds the licenses of prfl, .NET and the other libraries, and the `samply` folder holds samply's. Keep both when you share the app. After adding or updating a NuGet package, run `third-party/make-notices.py` and commit the result. A test fails if you forget.

## Tests

```sh
dotnet run --project tests/Prfl.Tests
```

Some tests need a small program with known call durations. They are skipped unless you build it and set `PRFL_WORKLOAD`. Most of them also need samply, and the attach test needs samply to be [signed](#set-up) on macOS. To run everything on macOS or Linux:

```sh
PRFL_WORKLOAD=$(tests/workload/build.sh) dotnet run --project tests/Prfl.Tests
```

On Windows, in PowerShell, with Visual Studio's C++ tools installed:

```powershell
$env:PRFL_WORKLOAD = tests\workload\build.cmd
dotnet run --project tests/Prfl.Tests
```

Windows asks for administrator permission three times during these tests, once for each recording. The test of the steps in a Windows recording uses stand-ins for `wpr`, so it only runs on macOS or Linux.

## Build telemetry

Avalonia, the UI framework, normally sends anonymous data when a project is built. `Directory.Build.targets` turns this off. See the note in that file if you use Avalonia's own developer tools.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

On Windows, there are two ways to request it:

- **Download names for Windows system functions from Microsoft**, in the recording window. It's off by default. prfl then asks Microsoft's symbol server for the debug information of the system libraries in the recording, which tells Microsoft the names and versions of those files. [Microsoft's privacy statement](https://www.microsoft.com/privacy/privacystatement) applies.
- **The `_NT_SYMBOL_PATH` environment variable**, if you've set it. samply then looks for debug information on the servers it lists.

Recordings stay on your computer.

## Code signing policy

- **Windows:** the app isn't signed yet. We plan to apply to SignPath Foundation, which signs open source projects for free.
- **macOS:** releases are signed with an Apple Developer ID and notarized by Apple.

Only prfl's own programs are signed as part of this project on Windows. It includes unchanged copies of samply, .NET and other open source libraries.

Roles:

- **Author, reviewer and approver:** [dakahler](https://github.com/dakahler)

Changes from anyone else are reviewed before they're merged. The approver has to approve the signing of each Windows release.

## Support

prfl is free. If it saved you some time, you can [buy me a coffee](https://buymeacoffee.com/dakahler).

## License

prfl is available under the [MIT license](LICENSE). samply and the other libraries it uses have their own licenses.
