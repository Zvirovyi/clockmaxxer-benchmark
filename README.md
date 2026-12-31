# Clockmaxxer

A stress test for AMD Radeon and NVIDIA GeForce graphics cards, made to find undervolts and overclocks that are not stable. For Linux and Windows.

Many stress tests put a constant, heavy load on the card. That lowers its clock, so the highest clocks are hardly tested. Clockmaxxer pushes the clock as high as it will go and then hits the card with sudden heavy work, as games do. It reports driver hangs, stalls and wrong calculation results.

> **This can freeze the screen, crash the graphics driver or restart the PC.** That is how an unstable setting shows itself. Save your work and close games first. You use it at your own risk.

## What to expect

- It has only been run on one card model, the Radeon RX 9070 XT, and this version only at stock settings under Linux. Other cards may work, but are untested.
- **NVIDIA support has never been run on an NVIDIA card.** The sensors, the hang check and the power levels were tried only with a stand-in for its driver. The [guide](https://github.com/Zvirovyi/clockmaxxer-benchmark/blob/main/docs/GUIDE.md#nvidia-cards) says what differs.
- **It has not been shown to catch a bad undervolt yet.** The design aims at that, but no undervolted card has been tested with it. If it finds yours, or misses it, [please report it](https://github.com/Zvirovyi/clockmaxxer-benchmark/issues).
- **The Windows version has never been run.** Its code passes the compiler checks. The Windows measurements in the results come from an older version.
- A clean run is no proof that a setting is stable. No test uses the AI hardware that FSR 4 needs, for example, so try your games as well.

## Download

Get the archive for your system from [Releases](https://github.com/Zvirovyi/clockmaxxer-benchmark/releases) and unpack it. Keep the files together in one folder.

**Linux:** start `clockmaxxer-gui`. It needs glibc 2.39 or later (Ubuntu 24.04, Fedora 40), `libxkbcommon` and `libxkbcommon-x11`, and Wayland or X11.

**Windows 11:** start `clockmaxxer-gui.exe`. The programs are not signed, so Windows may warn about them, and Smart App Control may block them.

Your card and driver need Vulkan 1.3, and ray tracing and mesh shaders for the full cycle. Clock, voltage, power and temperature are shown for AMD and NVIDIA cards. NVIDIA cards need NVIDIA's own driver.

You can also [build it yourself](https://github.com/Zvirovyi/clockmaxxer-benchmark/blob/main/docs/DEVELOPMENT.md).

## Check your card

1. Set your undervolt or overclock in the tool you normally use. Clockmaxxer never changes these settings.
2. Start the window. **Cycle** is already selected, with 60 seconds for each test. Press **Start**.
3. Watch or walk away. Most tests cover a whole monitor. The cycle runs seven tests, about 8 minutes a round, and repeats them until one fails or you stop it.
4. Press **Esc** to stop.

Then the result opens:

| Result | What it means |
|---|---|
| No failure seen, or stopped by you | Nothing went wrong so far. More rounds tell you more |
| Device lost, wrong results, stall, or a GPU hang recorded by the system | The setting is probably not stable. Raise the voltage or lower the clock a step, restart the PC and test again |
| Interrupted | The PC or the benchmark went down during the run. If the PC froze or restarted, treat it as a failure |
| Not a result, or invalid test | The test could not run. This says nothing about the card. **Details** shows why |

If a test also fails at stock settings, the cause is not your undervolt. It may be the driver, the card, or a bug in Clockmaxxer.

After a crash, start the window again. It says that the last run did not finish and shows which test was running.

## Without the window

```sh
./clockmaxxer cycle
./clockmaxxer run peak --seconds 60
./clockmaxxer list
```

On Windows the program is `clockmaxxer.exe`. The [guide](https://github.com/Zvirovyi/clockmaxxer-benchmark/blob/main/docs/GUIDE.md) describes all 15 tests, the options, the exit codes and the log files.

## Safety

- No test runs longer than 3 minutes, and only one run is possible at a time.
- It never changes driver, clock or system settings.
- It does not start while Rainbow Six Siege, Stalker 2 or Stellar Blade is running. Other games are not detected, so close them yourself.
- Reports stay on your PC, in a `logs` folder where you started the program. Nothing is sent anywhere.

## More

- [Guide](https://github.com/Zvirovyi/clockmaxxer-benchmark/blob/main/docs/GUIDE.md): the window, every test and option, logs, Linux notes and known limits
- [Results](https://github.com/Zvirovyi/clockmaxxer-benchmark/blob/main/docs/RESULTS.md): measurements from the RX 9070 XT
- [Development](https://github.com/Zvirovyi/clockmaxxer-benchmark/blob/main/docs/DEVELOPMENT.md): building, code layout and releases

## Report a problem

[Open an issue](https://github.com/Zvirovyi/clockmaxxer-benchmark/issues) with your card, system, driver version, settings, the test and its result. The report of the test, a `_report.txt` file in `logs`, helps too. Do not attach crash dumps (`.dmp`), because they can contain private data from memory.

## License

[MIT](https://github.com/Zvirovyi/clockmaxxer-benchmark/blob/main/LICENSE). The libraries it uses have their own licenses, which come with each download.

This project is not affiliated with AMD, NVIDIA or with the makers of any game or engine it names. The tests imitate kinds of game load and contain no game code or files.
