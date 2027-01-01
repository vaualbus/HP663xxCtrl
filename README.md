This program controls the HP/Agilent 66309, 66311, 66319, and 66321 instruments.

(C)2016 Nathan Conrad

The program is unfinished, but works well enough for my use on a 66309D. It's only been
tested on that particular model, and probably will not work on other models.

For the moment, I'm putting it on GitHub mostly as a backup copy of the code. That said, I hereby license it under the GPLv3.

The interface is very similar to that of the Agilent 14565B software.

The software is written using Microsoft .Net and communicates with the instrument using the IVI Visa COM library. I'm using the National Instruments VISA/GPIB drivers under Windows 10.

## Command line

`psu.exe` (project HP663xxCtrl.Cli) controls the same supplies without the window, for scripts and
for AI agents. Every command answers with JSON and an exit code. `psu help` explains everything,
and [AGENTS.md](AGENTS.md) is the guide for agents, to the program and to the code.

    psu status
    psu set --v 3.3 --i 0.5 --ovp 4
    psu on
    psu log --seconds 10 --csv boot.csv
    psu off

Copy `psu.example.ini` to `psu.ini`, next to `psu.exe`, to set the address of the supply and the highest
voltage and current that may be set. An output that is on is only changed with `--live`. The window
must be disconnected from the supply while `psu.exe` uses it. `--address SIMULATOR` works without hardware.
