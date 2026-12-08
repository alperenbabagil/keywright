# Keywright — "You hold the key"

36.0 s, 1920×1080, 30 fps, format `web` (the GitHub README video, under 10 MB).
Audience: developers who let CLI agents (Claude Code and others) drive their Mac.
After watching they should: install Keywright and take the permissions away from their terminal.
Tone: polished, calm and precise (a security tool; no hype). Voice: no, captions only. Music: default soft bed, ~110 BPM.
Fidelity: hybrid. Real captures from the user's Mac: Keywright's menu, its Touch ID sheets, Claude Code in a terminal,
Calculator, `keywright-check`. Drawn in HTML: the desktop frame, captions, the "usual way" diagram in `problem`, the end card.

Layout: one Mac screen frame, centred, carries the whole story. Inside it, the terminal sits left and Keywright's menu
drops from the menu bar top right; system sheets appear centred. Captions sit below the frame.

All captions are written by Claude (marked ✎); change any of them before capture.

| Time (s) | Beat id | Intent | On screen | Capture needed | Moves | Caption |
|---|---|---|---|---|---|---|
| 0.0–2.6 | hook | an agent is already driving the Mac | terminal: Claude Code calls Keywright; Calculator beside it shows 5 | `01-agent-working.png`, `02-calculator.png` | frame rises in 0.1 s; Calculator crossfades from 2+3 to 5 at 1.6 | ✎ "Your agent drives *your Mac*." |
| 2.6–6.6 | problem | the usual setup gives every process the keys | drawn: terminal icon holding Accessibility + Screen Recording badges, then small "npm script", "any CLI" icons light up | — (drawn) | badges pop in on the terminal; three process icons fan out 3.8–4.6; hold | ✎ "Usually your terminal holds the keys." → ✎ "So does *everything it runs*." |
| 6.6–9.2 | locked | Keywright holds them, and starts locked | camera to the menu bar; Keywright menu open: "Locked" | `03-menu-locked.png` | badges fly from the terminal to the Keywright icon; menu drops | ✎ "Keywright holds them. *Locked.*" |
| 9.2–12.4 | unlock | only your finger opens it | Touch ID sheet "unlock Keywright…" | `04-unlock-sheet.png` | click Unlock…; sheet scales in; fingerprint pulse | ✎ "It opens with *your finger*." |
| 12.4–16.8 | approve | every agent is named and asks first | approval sheet: "let claude (pid …) in Terminal control this Mac", program path | `05-approve-sheet.png` | sheet crossfades in; camera push-in on the program name 13.2–14.1, hold; pull-out 15.6 | ✎ "Every agent asks *first*." |
| 16.8–21.4 | work | approved, it works, and you can see it | terminal: tool calls succeed; menu: "Ready · locks in 14 min", Approved agents (1), recent calls | `06-agent-done.png`, `07-menu-ready.png` | crossfade terminal; menu drops; hold | ✎ "It works while you watch, *then locks itself*." |
| 21.4–25.8 | lock | one click and it's off | menu with Lock highlighted; terminal: the next call fails | `08-menu-lock.png`, `09-agent-refused.png` | click Lock; menu closes; terminal crossfades to the refusal | ✎ "Click Lock. *Off means off.*" |
| 25.8–30.6 | check | the terminal itself stays powerless | terminal: `keywright-check` with three ✓ | `10-check.png` | crossfade terminal; push-in on the ✓ lines, hold | ✎ "And your terminal stays *powerless*." |
| 30.6–31.4 | brand | the Mac gives way to the name | frame fades and shrinks a little | — | fade `main` 0.3 s | — |
| 31.4–36.0 | close | the name and one line stay | end card: app icon, "Keywright", tagline, repo URL | `assets/icon.png` (from Resources/AppIcon-1024.png) | reveal name, then tagline, then URL | ✎ "Agents drive. *You hold the key.*" |

Sections: `problem` 0–6.6 "The problem", `lock` 6.6–25.8 "The lock", `check` 25.8–30.6 "Your terminal", `end` 30.6–36.0 "Keywright".

Carried across each boundary: hook → problem: the terminal; problem → locked: the badges, flying to the icon;
locked → unlock: the frame and menu bar; unlock → approve: the sheet position; approve → work: the frame;
work → lock: the menu; lock → check: the terminal; check → brand: the frame, fading; brand → close: the end card fading in.

## Capture plan (on your Mac)

Keywright must be set up first (new bundle id: grant the three permissions again). Captures are retina PNGs.
Use ⌘⇧5 → "Capture Selected Window" (hold ⌥ to drop the shadow) or "Capture Selected Portion";
the system screenshot tool needs no permission for the terminal, which keeps the setup honest.

| File | State | How |
|---|---|---|
| `01-agent-working.png` | Claude Code in a terminal, mid-task: it has called Keywright to open Calculator and type 2+3= | window capture |
| `02-calculator.png` | Calculator showing 5 | window capture |
| `03-menu-locked.png` | Keywright menu open while locked | portion capture of the menu |
| `04-unlock-sheet.png` | the Touch ID sheet after clicking Unlock… | portion capture (may come out black; then we draw a frame with the real text) |
| `05-approve-sheet.png` | the approval sheet when Claude Code connects | portion capture |
| `06-agent-done.png` | Claude Code after the task: tool calls succeeded | window capture |
| `07-menu-ready.png` | menu unlocked: "Ready · locks in …", Approved agents (1), recent calls | portion capture |
| `08-menu-lock.png` | same menu with the pointer on Lock | portion capture |
| `09-agent-refused.png` | Claude Code after Lock: the next Keywright call fails | window capture |
| `10-check.png` | a terminal after running `keywright-check`: three ✓ and "OK." | window capture |

Use the same terminal window size, font and theme for 01, 06, 09 and 10.
