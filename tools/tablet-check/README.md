# Tablet check: Phase 7.5d voice (Panasonic CF-33 in place of the Dell 7220)

The owner chose the **Panasonic CF-33** (Intel i7-7600U, 2 cores / 4 threads, 16 GB, Windows 10 Pro) as the
stand-in for the Dell Latitude 7220 (8th-gen i5, 4 cores / 8 threads, 8 GB). Read its results with that in mind:

- **Speed:** the CF-33 has half the cores, so its times are roughly a worst case for the 7220.
- **RAM:** the CF-33 has twice the memory, so look at the llama-server working set and add the app, the AI
  service and Windows, then compare with **8 GB**, not with what the CF-33 has free.
- **Buttons, microphone and touch** are the CF-33's own, not the 7220's.

Developer tool only: never shipped, needs nothing from the internet, talks only to `127.0.0.1`.

## 1. Speed and RAM (script)

From the repo root in PowerShell (the model files are the tablet set from ADR-012):

```powershell
.\tools\tablet-check\Invoke-VoiceCheck.ps1 -Mode Run -LlamaServer .\Reference\llama.cpp\llama-server.exe -Model .\Reference\models\LFM3-Omni-2B-Q4_K_M.gguf -Mmproj .\Reference\models\mmproj-LFM3-Omni-2B-Q8_0.gguf -Label "CF-33, on AC, Windows voices"
```

Stop the AI service first if it is running on the same port (default 8091), or pass `-Port`. Without
`-LlamaServer` the script attaches to a server already on `-Port` (no load time). `-Threads 4` tries a thread count;
`-Image photo.jpg` times one photo inspection (7.4); `-SkipTtsClips` leaves out the Windows-voice clips.

Results land in `results\<date-time>\summary.md` and `results.json`: machine, model files, load time, working set
after load and peak, lowest free RAM, and for every clip the audio length, loudest level (dBFS), model time,
time ÷ audio length, word error rate, whether the numbers came back the same, and the transcript.

The silence (−45 dBFS), length (0.3–30 s) and runaway-transcript rules are the AI service's own
(`ai-service/voice/transcribe.py`); change them there first.

## 2. Real voices (script, at the tablet)

Set the microphone to test as the **default recording device** (Settings > System > Sound > Input), then record one
folder per condition:

```powershell
.\tools\tablet-check\Invoke-VoiceCheck.ps1 -Mode Record -ClipsDir .\tools\tablet-check\clips\quiet-bare-hands
```

It shows each test line (every 7.5b command: next step, readings in psi / V / °F / A / L/min, add note, a spec
question, yes, no), records 16 kHz mono WAV like the app, shows the level right away (red = digital silence:
muted or the wrong device), and ends with 3 s of room noise with nobody speaking. Say numbers the way a technician
would ("twenty-three hundred"). Write the condition in `CONDITION.txt` in the folder.

Conditions to record (one folder each), ideally with at least two speakers:

| Folder | Condition |
|---|---|
| `quiet-bare-hands` | quiet room, tablet held normally |
| `shop-noise` | in the shop with a compressor / GPU / engine running |
| `gloves` | work gloves on, pressing the on-screen Talk and the hardware key |
| `arm-length` | tablet on a bench or mount, speaker at arm's length |

Then run them all: add `-ClipsDir .\tools\tablet-check\clips` to the Run command. The WAV files stay on the tablet
(`.gitignore`); only `summary.md` / `results.json` are kept.

## 3. In the app (by hand)

1. **Push-to-talk key:** in Settings > Voice pick a key (default F9). Map one of the CF-33's programmable front
   buttons to that key in Panasonic's button utility. On Tech Chat and on a guided step, press once to start and
   once to stop. Note whether a held button repeats (the app ignores key repeat).
2. **Gloves:** with gloves on, tap Talk, Stop, Save / Throw away on the read-back, and Send. If the CF-33's touch
   utility has a glove mode, note whether it was on.
3. **Read-back and spoken answers:** on a guided measurement step say a reading; check you hear "I heard … Say yes
   to save it, or no." clearly in the shop noise, through the CF-33 speaker; turn on Read answers aloud in Tech Chat
   and check an answer is understandable.
4. **Silence:** in shop noise, tap Talk and say nothing: the app should say "No speech was heard" and not put words
   in the box. If shop noise is louder than −45 dBFS, the room-noise clip shows it; report the level.

## 4. What decides the engine (owner to confirm)

Proposed pass marks for keeping LFM3-Omni speech to text (no whisper.cpp), measured on the CF-33:

- a typical command clip (2–4 s) is transcribed in **about 5 s or less**;
- **no reading comes back with a different number** (a reading that comes back as words is refused by the app
  and is a usability problem, not a safety one);
- room noise never produces words;
- llama-server with the projector stays small enough that app + AI service + Windows fit in **8 GB**.
