# 7.5d voice check - 2026-11-30 18:26

Condition: CF-33, Windows voices only (speed baseline), quiet

- Machine: Panasonic Corporation CF-33-1, Intel(R) Core(TM) i7-7600U CPU @ 2.80GHz (2 cores / 4 threads), 15.9 GB RAM, Microsoft Windows 10 Pro 10.0.19045, on AC, plan: Balanced
- model: LFM3-Omni-2B-Q4_K_M.gguf (1048.7 MB)
- mmproj: mmproj-LFM3-Omni-2B-Q8_0.gguf (483.4 MB)
- llama-server: load 7.2 s, working set after load 2418.3 MB, peak 2754.2 MB; lowest free RAM during the run 8146 MB; threads llama.cpp default
- Speech to text: 20 of 20 clips transcribed; median 3.12 s per clip (max 5.33 s), median 1.08 x the clip length; warm-up 2 s
- **Numbers wrong:** tts-David-02-reading-psi (windows voice: David), tts-Zira-02-reading-psi (windows voice: Zira)
- Photo inspection: test.png (13 KB JPEG) took 58.1 s (status 200)

| Clip | Source | Audio s | Level dBFS | Model s | x audio | WER | Numbers | Outcome | Transcript |
|---|---|---|---|---|---|---|---|---|---|
| tts-David-01-next-step | windows voice: David | 1.63 | -16.4 | 1.97 | 1.21 | 0 | ok | transcribed | Next step. |
| tts-David-02-reading-psi | windows voice: David | 3.1 | -16 | 5.33 | 1.72 | 1.25 | ** (want 2300)** | transcribed | Reading is two thousand three hundred sites. |
| tts-David-03-reading-volts | windows voice: David | 3.36 | -14.8 | 3.51 | 1.04 | 0 | ok | transcribed | Reading is 12.4 volts at the battery. |
| tts-David-04-reading-temp | windows voice: David | 3.6 | -13.8 | 3.14 | 0.87 | 0 | ok | transcribed | Reading is 180 degrees Fahrenheit. |
| tts-David-05-reading-amps | windows voice: David | 2.49 | -13.6 | 2.68 | 1.08 | 0 | ok | transcribed | Reading is 35 amps. |
| tts-David-06-reading-flow | windows voice: David | 3.26 | -13.7 | 3.25 | 1 | 0 | ok | transcribed | Reading is 7.5 liters per minute. |
| tts-David-07-add-note | windows voice: David | 3.74 | -14 | 4.05 | 1.08 | 0 | ok | transcribed | Add note: Hydraulic hose is chafed near the boom pivot. |
| tts-David-08-question | windows voice: David | 3.87 | -14.4 | 3.83 | 0.99 | 0 | ok | transcribed | What is the main relief valve pressure on the 600I? |
| tts-David-09-yes | windows voice: David | 1.27 | -18 | 1.63 | 1.28 | 0 | ok | transcribed | Yes. |
| tts-David-10-no | windows voice: David | 1.13 | -18.7 | 1.66 | 1.47 | 0 | ok | transcribed | No. |
| tts-Zira-01-next-step | windows voice: Zira | 1.62 | -16.1 | 1.91 | 1.18 | 0 | ok | transcribed | Next step. |
| tts-Zira-02-reading-psi | windows voice: Zira | 3 | -13.3 | 2.98 | 0.99 | 1 | ** (want 2300)** | transcribed | Reading is two thousand three hundred psi. |
| tts-Zira-03-reading-volts | windows voice: Zira | 3.38 | -14 | 3.98 | 1.18 | 0 | ok | transcribed | Reading is 12.4 volts at the battery. |
| tts-Zira-04-reading-temp | windows voice: Zira | 3.44 | -14.1 | 3.1 | 0.9 | 0 | ok | transcribed | Reading is 180 degrees Fahrenheit. |
| tts-Zira-05-reading-amps | windows voice: Zira | 2.44 | -14.2 | 2.69 | 1.1 | 0 | ok | transcribed | Reading is 35 amps. |
| tts-Zira-06-reading-flow | windows voice: Zira | 3.24 | -14 | 3.25 | 1 | 0 | ok | transcribed | Reading is 7.5 liters per minute. |
| tts-Zira-07-add-note | windows voice: Zira | 3.64 | -14.5 | 3.72 | 1.02 | 0.2 | ok | transcribed | Add note hydraulic hoses chafed near the boom pivot. |
| tts-Zira-08-question | windows voice: Zira | 4.08 | -14.5 | 3.87 | 0.95 | 0 | ok | transcribed | What is the main relief valve pressure on the 600I? |
| tts-Zira-09-yes | windows voice: Zira | 1.34 | -17.9 | 1.72 | 1.28 | 0 | ok | transcribed | Yes. |
| tts-Zira-10-no | windows voice: Zira | 1.14 | -16.6 | 1.67 | 1.47 | 0 | ok | transcribed | No. |

## Photo inspection answer

The photo is completely black; no equipment or area is visible.
