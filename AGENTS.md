# Guide for AI agents

This repository controls bench power supplies from Windows, over VISA (GPIB and so on). It has two programs:

- `HP663xxCtrl.exe`: the window, for people.
- `psu.exe`: the command line, for agents and scripts. Same drivers, no window needed.

To **use** a supply, read part 1. To **change the code**, read part 2 as well.

# Part 1: using psu.exe

## Safety rules

A supply may be feeding real hardware, and a wrong command can destroy it.

1. Run `psu status` first. It does not change the outputs, their voltages and currents, or the protections. Like every command that
   connects, it stops a measurement that the instrument is running and clears its error list.
2. Do not switch off, change or reset an output that is on unless the user asked for that.
3. `--live` allows a change on an output that is on. Add it only when the user wants the change on the
   running hardware, never just because a command was refused.
4. `off` and `clear` do not ask for `--live`. `off` cuts the power at once. `clear` feeds the load again if
   its output is still enabled.
5. Before `on`, check `set_voltage` and `set_current` in `psu status`. If you do not know what the
   hardware needs, ask the user.
6. `psu.ini` holds the user's limits. Do not create or change it, and do not get around it: ask the user.
   Without that file there are no limits except those of the instrument. `user_limits` in `psu info` shows them.
7. If a protection trips, tell the user. Do not clear it and try again by yourself.
8. Do not send commands to the instrument with another program to do what `psu` refuses.

Outputs stay as they are when `psu` ends. There is no automatic switch off.

## Starting

After a build the program is `HP663xxCtrl.Cli\bin\Release\psu.exe`. It needs the other files of that folder.

The address comes from `--address`, or from `address = ...` in `psu.ini` next to `psu.exe`. `psu list` shows the
addresses that VISA finds.

To practise, use `--address SIMULATOR`. It is a simulated 66319D, and it remembers its settings from one
command to the next. Its load is fixed: about 0.1 A with peaks of 0.5 A.

    psu status
    psu set --v 3.3 --i 0.5 --ovp 4
    psu on
    psu log --seconds 10 --interval 0.01 --csv boot.csv
    psu off

## Answers

Every command except `help` and `shell` prints one JSON object. `shell` prints one line of JSON for each command.

    {
      "ok": false,
      "error": "Output 1 is on and may be feeding something. Nothing was changed. ..."
    }

| Exit code | Meaning | What to do |
|---|---|---|
| 0 | done | |
| 1 | failed: no connection, a tripped protection, refused by the instrument | read `error`, then `psu status`: part of the command may be done |
| 2 | wrong command, or a function this instrument does not have | correct it, see `psu help` and `psu info` |
| 3 | refused for safety, nothing was changed | read `error`. Ask the user, unless they already asked for exactly what it needs |

- Units are V, A, seconds and degrees C. Numbers have a decimal point and no unit: `--v 3.3`.
- `null` means not measured, or no limit in `user_limits`. `"over range"` means above the measuring range. In CSV files these are
  an empty cell and `inf`.
- `warning` can come with `ok: true`. Report it: it says that the output reached its current limit, or came close.

## Commands

| Command | What it does |
|---|---|
| `list` | addresses found by VISA |
| `info` | model, functions, highest settings, limits of the user |
| `status` | settings, readings and protections |
| `set [--ch 1\|2] [--v V] [--i A] [--ovp V\|off] [--ocp on\|off] [--live]` | changes only what is given, never switches an output on |
| `on [--ch 1\|2\|all]` | without `--ch`: output 1. Fails if it does not stay on |
| `off [--ch 1\|2\|all]` | without `--ch`: **all** outputs |
| `clear` | clears a tripped protection |
| `range --max A [--live]` | the smallest current measuring range that fits |
| `detector --type dc\|acdc` | current detector |
| `comp --type NAME [--live]` | output compensation, names in `psu info` |
| `reset [--live]` | factory settings, outputs off |
| `log --seconds S [--ch 1\|2] [--mode current\|voltage\|dvm] [--interval S] [--csv FILE]` | mean, lowest and highest value over a time |
| `wave [--mode current\|voltage] [--points N] [--interval S] [--level X] [--edge rising\|falling\|either] [--hysteresis X] [--offset N] [--timeout S] [--csv FILE]` | fast waveform of output 1, at once or from a trigger |
| `hist --seconds S [--mode current\|voltage\|dvm] [--interval S] [--bins N] [--low X --high X] [--csv FILE]` | how often each level occurs |
| `shell` | several commands over one connection |
| `help` | the full text, always right for the program you have |

Good to know:

- `set` refuses a voltage above the OVP level. Give `--ovp` in the same command, but ask before raising a level that the user chose.
- `--ovp` and `--ocp` belong to output 1.
- Some older 66309 switch both outputs together (`one_switch_for_both` in `psu info`): `on` and `off` then need `--ch all`.
- On the Keysight B296x, `range` needs `--live` while an output is on, because it also changes the source, and `log` is refused
  while the output is off, because measuring would switch it on.
- There are no commands for raw SCPI or for the saved presets, on purpose: they would bypass the limits.

## Which measurement

- **One reading now:** `status`.
- **Consumption over seconds or hours:** `log`.
- **Short pulse or start-up, in detail:** `wave`. At most 4096 points, 15.6 µs apart or slower. With `--level` it waits for a
  trigger, and fails after `--timeout` seconds (10 if not given) without one.
- **How high the peaks are and how often:** `hist`, which reads 64000 times a second. Its levels are only as exact as
  `bin_width`: use `--low` and `--high` to look closer.

If values are over range, choose a higher range with `range --max`.

`--csv` writes all the points, and fails if the file exists. The answer has only the summary and the path, so read the file for the rest.
`log` and `hist` run for the whole `--seconds`: give your own tool a longer timeout than that.

## Several commands in one connection

`shell` reads one command per line from its input, and is faster than starting `psu` each time. It ends at the
first command that fails, so an `on` after a refused `set` does not run. In PowerShell:

    "set --v 3.3 --i 0.5 --ovp 4", "on", "log --seconds 5" | .\psu.exe shell --address SIMULATOR

## One program at a time

Only one program can use an instrument. "in use by another program" means the window is connected, or another `psu` is running.
Ask the user to disconnect the window; do not close it yourself.

# Part 2: the code

C#, WPF, .NET Framework 4.8. VISA comes from the IVI VISA.NET library (`Ivi.Visa`), which must be installed.

| Project | Contents |
|---|---|
| `HP663xxCtrl` | the window, and the drivers that both programs use |
| `HP663xxCtrl.Cli` | `psu.exe`, which uses `HP663xxCtrl.exe` as a library |
| `HP663xxCtrl.Tests` | tests on fake instruments |

## How it fits together

    window -> MainWindowVm -> InstrumentWorker (own thread) -+
                                                             +-> IFastSMU driver -> VISA -> instrument
    psu.exe -> PsuCommand -----------------------------------+

- `IFastSMU.cs`: what every driver can do. The `Has...` properties say which functions an instrument has.
- `ScpiSupply.cs`: what the real drivers have in common.
- `HP663xx.cs`: 66309B/D, 66311B/D, 66312A, 66319B/D, 66321B/D, 66332A. `K2304.cs`: Keithley 2304A. `B296x.cs`: Keysight B296x.
- `SimulatedSupply.cs`: the simulator.
- `InstrumentWorker.cs`: runs the driver for the window on one thread. Only that thread may talk to the instrument.
  `CreateDriver` picks the driver from the answer to `*IDN?`, for both programs.
- `InstrumentLock.cs`: keeps two programs from using one instrument.
- `PsuCommand.cs`: all the commands of `psu.exe`. `Options.cs` reads the command line, `BenchSettings.cs` reads `psu.ini`,
  `Json.cs` writes the answers, and `Help.txt` is the text of `psu help`.

## Building and testing

Build `HP663xxCtrl.sln` with Visual Studio or MSBuild. The NuGet packages of `HP663xxCtrl\packages.config` must be restored first.

    MSBuild.exe HP663xxCtrl.sln /p:Configuration=Debug
    HP663xxCtrl.Tests\bin\Debug\HP663xxCtrl.Tests.exe
    HP663xxCtrl.Tests\bin\Debug\HP663xxCtrl.Tests.exe cli-settings cli-measuring cli-bus

Without arguments all tests run; with names only those groups. The names are in `Main` of `HP663xxCtrl.Tests\Program.cs`. Groups can run at
the same time in separate processes. The exit code is the number of failed checks.

**Never run `HP663xxCtrl.Tests.exe real ...` unless the user asks for it.** It talks to a real supply and switches its outputs on. The
load must be disconnected.

A build fails while the program it replaces is running. Ask the user to close it; do not stop it yourself.

## When you change something

- Keep the code plain and simple, like the code around it.
- A new command or option of `psu.exe` needs its text in `Help.txt`, a test in `CliTests.cs`, and a line in this file.
- Keep the safety rules: `set` never switches an output on, a change that affects an output that is on needs `--live`, the limits of
  `psu.ini` are checked before anything is sent, and everything typed is checked before connecting where that is possible.
- Use the `Has...` properties instead of checking the model outside the drivers.
- Test on the fake instrument or the simulator, not on the user's supply.
