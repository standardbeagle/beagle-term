# Summit rubric: how films are made

Fixed on 1 January 2027, before the first round was judged. Every round is scored against this text, so scores compare between rounds. One change since: the list of deliverables, when one was dropped.

You judge how well one part of our film making is optimized. The artifact says which part, and you score only that one:

- **fleet**: recording one film of BeagleTerm on a shared runner: booking, build reuse, the recording itself, the encodes and the way back. You get the scripts that do it and the evidence of one real recording.
- **filmcut**: our own program in Rust that is to replace ffmpeg for our films. Its goal is to be optimized for our needs only, without ffmpeg's general features, and to be more stable for our uses. You get its source, how the film engine calls it, and every ffmpeg call of one real recording, which is what it has to replace.

**The reader** maintains these scripts and decides what to do next: which change saves the most time, processor time, memory or failures for the least new code?

judges: astra=1, fable=1, glm=0.5
attributes: speed=2, resources=1.5, stability=2, minimalism=1.5, evidence=1, accuracy=1

Score each attribute 1 to 10. A 10 means:

- `speed`: the time from the command to the finished files is close to what the film's own length and the hardware force. Nothing waits that could overlap, and nothing is done twice.
- `resources`: the cores and memory booked match what is used in each stage, and no picture is decoded or encoded more often than the finished files need.
- `stability`: no step can hang, leave something behind or deliver a broken film without saying so. Every failure has a bound, a clear message and a cheap way to go on.
- `minimalism`: it does what our films need and nothing else. For filmcut: every format, option and code path is one our films use, and every ffmpeg call of ours has a place to go. For the fleet: few steps, tools and settings.
- `evidence`: the figures show where time and resources go, well enough to choose the next change and to prove it afterwards.
- `accuracy`: comments, documents and messages agree with the code and the figures.

## House rules (do not penalise)

- Films are recorded in real time from the real app, so the takes cannot be shorter than what they show.
- The deliverables are fixed: WebM (VP9 and Opus), MP4 (H.264 and AAC), captions, and a poster, in the limited colour range. Until 2 January 2027 (round 1) an animated picture for the README was one of them; now a film has one only on request.
- The narration is spoken beforehand on the machine that has the key.
- The runners are shared with other work. Waiting for room is normal; what we do with the room is not.
- One recording was measured, on a busy machine. Say where that limits a conclusion.

## Target

Weighted median 9 or more, every attribute 8 or more.

## Answer

Judge from the figures and the source you got. Mark a guess as one. Output ONLY a JSON object:

```
{"scores": {"speed": n, "resources": n, "stability": n, "minimalism": n, "evidence": n, "accuracy": n, "overall": n},
 "verdict": "two sentences",
 "top_problems": ["at least 5, worst first, each with the file and line or the figure it is about"],
 "improvements": [{"title": "...", "what": "the concrete change, with file names", "reason": "what it saves, from the figures", "effort": "S|M|L"}]}
```
