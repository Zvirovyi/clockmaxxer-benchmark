# Results: one RX 9070 XT, 27-28 December 2026

ASUS Radeon RX 9070 XT, Ryzen 7 9800X3D, Windows 11 26H2, Adrenalin 26.12.1. Every chip is different, so treat these as one example. Most settings were run once.

## Maximum clock

Highest reading from `peak` and `clockmax`, 60 seconds each:

| Max frequency offset | Highest clock | Result |
|---|---|---|
| 0 | about 3330 MHz | Clean |
| +100 MHz | 3426 MHz | Clean (`peak` and `siegeclock`) |
| +150 MHz | 3479 MHz | Clean, heavy loads included |
| +200 MHz | 3532 MHz | Clean, light tests only |
| +250 MHz | 3577 MHz | Clean, light tests only |
| +300 MHz | 3628 MHz | Clean, light tests only |
| +350 MHz | 3678 MHz | Clean, light tests only |
| +400 MHz | 3729 MHz | Clean, light tests only |

- **The limit at stock is voltage**, about 1180 mV. No workload got meaningfully past 3335 MHz in these runs, across 14 probes and 23 combinations of job length and gap. One earlier run read 3343 MHz and was not reproduced.
- **The extra clock is real in light compute work.** At +400 MHz the clock was 12% higher, and fixed jobs finished 12-14% faster. The stock run had hardware-accelerated GPU scheduling (HAGS) off and the +400 run had it on.
- **Heavy loads were not tested above +150 MHz**, so these numbers do not show a stable overclock.

## What moves the clock

| Setting | Effect |
|---|---|
| Clock offset | Raises the peak and medium loads. At +150 MHz, steady `siege` phases gained about 90 MHz |
| +10% power limit | No change to the peak. Full-load 4K went from 2880 to 3042 MHz. No extra frames in `siege` |
| Lower power draw | The peak needs less than about 110 W. Fully loaded 4K at stock ran at about 2600-3000 MHz |
| Temperature | Roughly 1 MHz per degree C |
| HAGS on or off | No visible difference |

## Driver timeouts

**No valid test here has caused a driver timeout.** That includes HAGS on and off, brief power readings up to 582 W, about 1 TB of video memory traffic in a minute, and all loads running together. The one hang came from a first-generation test with a known bug, a ray tracing structure overwritten while in use.

Three real hangs in Rainbow Six Siege were confirmed from Windows kernel dumps on this card with Adrenalin 26.12.1. They came 8 to 9 minutes after launch, and Windows had to reset one GPU engine each time. The dumps do not show which engine or shader was responsible. The hangs have not been seen since a reboot, at about the time HAGS was turned on. That link is not proven.
