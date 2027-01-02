## Download

| Download | For |
| --- | --- |
| `mac-arm64.dmg` | Macs with Apple silicon, macOS 14 or later |
| `mac-x64.dmg` | Macs with an Intel processor, macOS 14 or later |
| `windows-x64.zip` | Windows 10 and 11 |

**Mac:** open the file and drag prfl to Applications.

**Windows:** unzip the whole folder, then run `prfl.exe`. It isn't signed, so Windows may warn about an unknown publisher. Choose **More info**, then **Run anyway**.

See also: [what prfl does](https://github.com/dakahler/prfl#readme), [code signing policy](https://github.com/dakahler/prfl#code-signing-policy), [privacy](https://github.com/dakahler/prfl#privacy) and [how to uninstall](https://github.com/dakahler/prfl#uninstall).

## New in 1.1

- **[Compare two recordings](https://github.com/dakahler/prfl#compare-two-recordings).** See a function's histograms from before and after a change in one chart. The function list and the summary show what changed most.
- **[Look at part of a recording](https://github.com/dakahler/prfl#look-at-part-of-a-recording).** Drag along the time scale in the timeline, and every view shows only that time.
- **[Look at a single frame](https://github.com/dakahler/prfl#main-loop).** Double-click it on the time scale, then use the arrows to go to the next or previous one.
- **Tabs.** Each recording opens in its own tab, so you can have several open at once.
- **[Settings](https://github.com/dakahler/prfl#settings).** Choose where recordings are saved, the usual sampling rate, and a light or dark appearance. prfl can also open the same tabs again when it starts.

**Changed:** when the histogram is zoomed in, dragging now moves it. To select a range of durations, drag along the axis.

**Fixed:**

- Different functions with the same name, such as static functions in C, were counted as one. They're now listed separately, with their file names.
- Closing the window while recording could leave the recorded program running. prfl now offers to stop and save the recording first.
- On a Mac, a program that ignored **Stop recording** kept the recording going. Choosing it again now insists, and a third time ends the program.
- Opening a damaged recording now shows a message that says so.
- When a recording has several problems, prfl now shows all of them, not just one.
