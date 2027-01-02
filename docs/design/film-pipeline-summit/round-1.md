# How films are made, round 1

**Result: recording on the fleet 6.1 out of 10, filmcut 5.9. The target is 9, with no attribute under 8.** filmcut makes the
same film with less than a fifth of ffmpeg's processor time, but BeagleTerm cannot use it yet: the film does not say which
colours it has, and our delivery refuses it.

Scored on 2 January 2027 with [the rubric](../../content/summit-rubric-optimization.md). "filmcut" is agnt's own video program
(`site/screenshots/filmcut` in github.com/standardbeagle/agnt), which is to replace ffmpeg for our films and nothing else.

| | |
|---|---|
| Film | `asks-with-buttons`, 93 s, 1920x1080, one browser take, nine voice lines |
| Runner | a shared one with 32 cores and a load of about 100; 3 cores and 4 GB booked |
| With ffmpeg | BeagleTerm's pinned engine, agnt `a54b4721ea` |
| With filmcut | agnt `fed9a37578`, filmcut built from it |

One recording of each was measured, on a busy machine. Processor time compares well; clock times are rougher.
The recording with filmcut ended at the refused MP4, so its evidence was fetched from the runner and its end written in by hand.

## Votes

| Subject | Judge | Speed (x2) | Resources (x1.5) | Stability (x2) | Minimalism (x1.5) | Evidence (x1) | Accuracy (x1) | Weighted |
|---|---|---|---|---|---|---|---|---|
| fleet | astra | 5 | 5 | 6 | 7 | 8 | 7 | 6.1 |
| fleet | fable | 5 | 5 | 6 | 6 | 7 | 7 | 5.8 |
| fleet | glm (x0.5) | 6 | 6 | 8 | 7 | 9 | 8 | 7.2 |
| **fleet** | **median** | **5** | **5** | **6** | **7** | **8** | **7** | **6.1** |
| filmcut | astra | 7 | 7 | 4 | 6 | 6 | 6 | 5.9 |
| filmcut | fable | 6 | 6 | 5 | 6 | 5 | 6 | 5.7 |
| filmcut | glm (x0.5) | 6 | 7 | 5 | 8 | 7 | 8 | 6.6 |
| **filmcut** | **median** | **6** | **7** | **5** | **6** | **6** | **6** | **5.9** |

No vote is missing. This is the second vote. The first one (5.7 for the fleet) had evidence with faults of the collector: no
waiting time, a wrong number of cores, and no recording made with filmcut. They were fixed, and the panel voted again.

## Figures

| Stage | With ffmpeg | With filmcut |
|---|---|---|
| Waiting for room on the runner | 538 s | 1200 s |
| Build BeagleTerm and the app's box | 100 s | 105 s |
| Record the take | 162 s, 56 of them its first encode | 107 s |
| Put the film together | 130 s | 96 s |
| WebM and MP4 | 52 s | 35 s, then refused |
| Poster and animation | 50 s | not reached |

| Up to the finished WebM | With ffmpeg | With filmcut |
|---|---|---|
| Processor time of ffmpeg or filmcut | about 400 s | 71 s |
| Times the picture is encoded | 4 | 1 |
| Largest memory of one call | 721 MB | 211 MB |
| Cores busy while it cuts, of 3 booked | 2.2 | 1.0 |

What ffmpeg was needed for in this film, and where filmcut stands:

| Need | In filmcut |
|---|---|
| Frame lists and takes in; trim, scale, pad, slow zoom, captions, wordmark, logo | yes |
| VP9 and Opus in WebM; voice, music and effects mixed and levelled; finding still parts | yes |
| MP4 (H.264 and AAC) | no; the largest single call, 98 to 156 s of processor time and 1.4 GB |
| Poster and animation (WebP) | no |
| Lengths of the voice files, loudness of the music, colour range (`ffprobe`, `ebur128`) | no |

## Problems, worst first

| # | Subject | Problem | Found by |
|---|---|---|---|
| 1 | filmcut | The film has no colour information, so the MP4 made from it is refused and the recording fails | the recording, all three |
| 2 | fleet | The picture is encoded four times before the finished WebM, 400 s of processor time; the pinned engine is from before filmcut | all three |
| 3 | fleet | The build takes 100 s, a fifth of the run, although almost nothing changed | astra, fable |
| 4 | filmcut | It uses one core of three, and its report does not say where the time goes | all three |
| 5 | fleet | The README animation takes 49 s and 21 MB per film, and nobody uses it | our check |
| 6 | filmcut | Every 1920x981 take is scaled to 1920x980, for one line: slower and softer | fable, glm (first vote) |
| 7 | filmcut | MP4, poster and animation still decode the finished film again | all three |
| 8 | filmcut | A take cut short, or a voice line past the end, goes into the film without a word | astra, fable |
| 9 | fleet | Encodes, copies and locks have no limit, and three error messages can never be printed | astra, fable |
| 10 | fleet | The booking does not fit: 1.7 of 3 cores used, while the containers run outside it with a cap as large again | astra, fable |

## Tasks

In the backlog, each with a plan. A task starts by itself once those it waits for are on main.

| Task | Project | Problems | Waits for |
|---|---|---|---|
| `bl_24698d92a6` label the film's colours, and test it as its users do | agnt | 1 | |
| `bl_07e426572b` fail early and never deliver a damaged film in silence | agnt | 8 | `bl_24698d92a6` |
| `bl_ad6afd26bb` use the booked cores, and report where the time goes | agnt | 4, 6 | `bl_07e426572b` |
| `bl_780e90d645` a place for the remaining ffmpeg calls | agnt | 7 | `bl_ad6afd26bb` |
| `bl_d37d82386b` a delivery that is shorter, bounded and complete | beagle-term | 5, 9 | this change |
| `bl_7b8ff9c080` make films with filmcut instead of ffmpeg, and round 2 | beagle-term | 2 | `bl_24698d92a6`, `bl_d37d82386b` |
| `bl_a0444da576` skip an unchanged build, and book what a recording uses | beagle-term | 3, 10 | `bl_7b8ff9c080` |

## Not taken up

- **Shorten ffmpeg's chain in the engine** (30 fps takes, one encode less): moving to filmcut removes the chain.
- **Remove VP8 and the slower encoder mode from filmcut**: both are used, by Playwright's own recordings and by films that ask
  for high quality.
- **Link x264 into filmcut**: agnt is under the Apache licence, x264 under the GPL. The task compares other ways.
- **Run the MP4 and the animation side by side**: without the animation there is little left to overlap.
