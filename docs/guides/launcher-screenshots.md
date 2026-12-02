# Capturing the Pre-flight and Smoke tab screenshots

The screenshots cannot be produced from this session: the launcher is a WPF
window, and there is no interactive desktop to capture here. This file records
the exact steps so the shots can be taken on a normal desktop and the result
matches what the code renders.

## What to run

```powershell
dotnet build tools/launcher -c Release
tools\launcher\bin\Release\net8.0-windows\win-x64\RedHex Launcher.exe
```

The launcher is safe to start without the runtime: nothing launches the game
until **Launch** or **Start A/B** is pressed. Do not start
`redhex.exe` while a measurement is running elsewhere (heavy.lock).

## Pre-flight screenshot (Home)

1. Open the launcher. The **Home** tab is shown by default.
2. Scroll to the **Pre-flight checklist** card, above the Launch row.
3. The eight rows read, top to bottom: CPU and AVX2; AMD GPU and Adrenalin
   driver; Resizable BAR; Pagefile and free commit; Shader cache for this
   runtime build; No runtime or build tool running; Game Mode and HAGS; Runtime
   files and SHA-256.
4. Expected shape on a normal bench: the AMD GPU, CPU, memory and process rows
   green; Resizable BAR amber reading `unknown` (it cannot be detected without
   guessing); the shader cache amber until a warm has run.
5. The **Re-check** button is in the card's header, and the shader-cache row
   carries **Warm shaders now** while it is amber.
6. Capture the window at 96 DPI and again at 150% scaling to show nothing clips.
   Avoid showing the Target Console Executable path: it is a personal path.
   Either crop it or point the box at a neutral placeholder before shooting.

## Smoke tab screenshot

1. Click **Smoke** in the left rail.
2. The card order is: Configurations (A and B, profile combos, frame generation
   checkboxes, runs per configuration, warm-up dropped, run length, PresentMon,
   route phases); the run card (status, phase, large countdown, Start A/B,
   Stop); the summary card (verdict, per-configuration table, Export report).
3. Capture with two configurations chosen and the countdown showing `—` (idle).
4. A second screenshot during a run shows the countdown and the phase label
   (`Idle`, `On foot`, `Driving`); a third after a run shows the summary table
   and the verdict line.
5. Do not capture a run that contains real captured data on screen: the summary
   is numbers only, which is fine, but keep any file paths out of frame.

## Notes

- The report and the run cards stay in `runs\` under the runtime folder, which
  is git-ignored. Only `docs/reports/sample-ab-report.md` is committed, and it is
  generated from hand-written fixtures by `SampleReportTests`.
- Screenshots of launcher chrome are allowed by `docs/asset-policy.md`; game
  frames are not.
