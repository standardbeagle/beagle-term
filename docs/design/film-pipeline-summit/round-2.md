# How films are made, round 2

**Result: recording on the fleet 7.4 out of 10 (round 1: 6.1), filmcut 7.8 (5.9). The target is 9, with no attribute under 8.**
BeagleTerm's films are now made with filmcut. Up to the finished WebM that takes 52 s of processor time instead of 467 s, and the
picture is encoded once instead of four times. The largest costs left are the build and the MP4, and both have a task.

Scored on 2 January 2027 with [the rubric](../../content/summit-rubric-optimization.md). [Round 1](round-1.md) has the start.

| | |
|---|---|
| Film judged | `asks-with-buttons`, 93 s, 1920x1080 |
| Runner | the same shared one, 32 cores; 3 cores and 4 GB booked |
| Before | the scripts at `14a6955a74`, agnt `a54b4721ea`, films made with ffmpeg |
| Now | agnt `64d8380c85`, filmcut built from it on the runner |

## Votes

| Subject | Judge | Speed (x2) | Resources (x1.5) | Stability (x2) | Minimalism (x1.5) | Evidence (x1) | Accuracy (x1) | Weighted |
|---|---|---|---|---|---|---|---|---|
| fleet | astra | 7 | 7 | 7 | 8 | 8 | 8 | 7.4 |
| fleet | fable | 5 | 6 | 7 | 6 | 7 | 7 | 6.2 |
| fleet | glm (x0.5) | 7 | 7 | 8 | 8 | 8 | 8 | 7.6 |
| **fleet** | **median** | **7** | **7** | **7** | **8** | **8** | **8** | **7.4** |
| filmcut | astra | 8 | 8 | 7 | 8 | 8 | 8 | 7.8 |
| filmcut | fable | 7 | 6 | 7 | 6 | 6 | 7 | 6.6 |
| filmcut | glm (x0.5) | 9 | 9 | 9 | 9 | 8 | 9 | 8.9 |
| **filmcut** | **median** | **8** | **8** | **7** | **8** | **8** | **8** | **7.8** |

No vote is missing. filmcut's judges read the source of the pinned commit, and the evidence of the ffmpeg recording beside it.

## Figures

Clock times follow the load of the shared machine, so compare the processor time.

| | `asks-with-buttons`, before | now | `ssh-host`, before | now |
|---|---|---|---|---|
| Length of the film | 93 s | 93 s | 127.7 s | 127.7 s |
| Load at the start | 198 | 138 | 188 | 190 |
| **Processor time up to the WebM** | **467 s** | **52 s** | **586 s** | **34 s** |
| Largest memory of one call up to there | 714 MB | 259 MB | 704 MB | 281 MB |
| Put the film together | 292 s | 57 s | 304 s | 45 s |
| MP4 and poster, processor time | 128 s | 82 s | 126 s | 56 s |
| Run, cores on average | 1.3 | 1.3 | 1.4 | 1.1 |
| Run and containers together, largest memory | 2.2 GB | 1.7 GB | 1.8 GB | 1.7 GB |

`asks-with-buttons` was recorded twice with filmcut. The first time the app answered more slowly, and the film came to 99 s, with
42 s of processor time. Building filmcut, once per pinned engine, was part of the 63 s that fetching the new engine took.

### The same takes, cut by both

The kept takes of that 99 s recording were also cut with the new engine's ffmpeg renderer:

| | ffmpeg | filmcut |
|---|---|---|
| Processor time up to the WebM | 441 s | 42 s |
| Length | 99.43 s | 99.40 s |
| Loudness, peak | -16.1 LUFS, -4.0 dBFS | -16.0 LUFS, -4.1 dBFS |
| WebM | 21.4 MB | 18.5 MB |
| MP4 | 22.7 MB | 23.0 MB |

Chromium 159 showed both at eight times. In the app's pictures the colours differ by at most 0.2 of 255 levels on average, on the
closing card by 1.2, and as much in the MP4 as in the WebM. By eye they are the same film; some pictures change one step earlier
or later.

**The poster.** At 22.4 s the film shows its picture from 22.33 s. `ffmpeg -ss` took the one from 22.47 s; `finish.sh` now takes the
one on screen. That reads the film from its start: 3 s instead of 0.4 s.

**A recording that failed.** The first `ssh-host` take had 2.6 s without voice, sound or movement, and the pacing lint refused it.
ffmpeg's cut of the same take was refused for the same span, so the renderer is not the cause. The second take passed.

## Problems, worst first

Each was checked against the code.

| # | Subject | Problem | Found by | Goes to |
|---|---|---|---|---|
| 1 | fleet | The build takes 96 s, a third of the run, although almost nothing changed | all three | `bl_a0444da576` |
| 2 | filmcut | The MP4 decodes the finished film again: 79 s of processor time and 1.3 GB, more than the cut itself | astra, fable | `bl_e97c87462a` |
| 3 | fleet | The booking does not fit: 1.3 of 3 cores used, and the app's container has a cap as large again beside it | all three | `bl_a0444da576` |
| 4 | fleet | A film without sound, or an MP4 cut short, would be delivered without a word | all three | `bl_701c56d6d9` |
| 5 | filmcut | The cut has no time limit of its own; only the 15 minutes of the whole take end it | all three | `bl_8a8b72ded8` |
| 6 | both | 22 s of "assemble" belong to no program in the evidence, and filmcut's own report is not kept | all three | `bl_701c56d6d9`, `bl_8a8b72ded8` |
| 7 | both | The poster reads 22 s of film for one picture | all three | `bl_e97c87462a` |
| 8 | filmcut | A sound file is read whole before its length is checked; the ducking times are not checked at all | astra, glm | `bl_8a8b72ded8` |
| 9 | filmcut | A take whose container alone names another matrix is accepted, against the README | astra | `bl_8a8b72ded8` |
| 10 | fleet | With `--each`, the films after a failed build go on without one | astra | `bl_a0444da576` |

agnt has since merged what 2 and 7 need (pull request 206: filmcut writes the MP4 and the poster while it cuts, and measures the
voice files in one call). `bl_e97c87462a` takes it up here. `bl_701c56d6d9` and `bl_8a8b72ded8` are new.

## Not taken up

- **Remove the ffmpeg renderer now**: it is how this round compared the same takes. fable suggests it after a few more films.
- **Remove WebM takes from filmcut**: Playwright's own recordings use them.
- **Run the MP4 and the poster side by side**: both move into the cut.
- **Swap the delivered folder atomically**: the old one goes only when the new one is whole, and the gap is one rename on the same disk.
