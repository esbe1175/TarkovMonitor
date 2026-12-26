# TarkovMonitor

[![build-dev](https://github.com/the-hideout/TarkovMonitor/actions/workflows/build-dev.yml/badge.svg)](https://github.com/the-hideout/TarkovMonitor/actions/workflows/build-dev.yml)

[![Discord](https://img.shields.io/discord/956236955815907388?color=7388DA&label=Discord)](https://discord.gg/XPAsKGHSzH)

TarkovMonitor reads Escape from Tarkov’s game logs to show your raid status, play event cues, and update task progress on Tarkov Tracker.

## Features

- **Overview** shows matching, raid status, elapsed time, the Scav cooldown, and integration status. **Activity** keeps a filterable log of events and available actions.
- **Squad plan** puts pinned quests, map objectives, and each teammate’s progress in one checklist. Map, task, and team links open in your default browser.
- Audio notifications
    - Match found
    - Raid starting
    - Restart failed tasks
    - Runthrough time elapsed
    - Turn air filter on/off
    - Scav cooldown
    - Quest Items Reminder (does not check for actual quest items, just a friendly reminder to allow you to back out of matching)
    - Customizable sounds for all of the above
- Goon tracking
    - Submit reports when you see the Goons to help other players find them
- Connect to the Tarkov.dev website via remote code
    - Automatically load the website map for the map you're playing on
    - Take an in-game screenshot and show your position on the website map
- Connect to Tarkov Tracker via API token
    - Automatically mark quests as complete as you complete them
- Statistics (all stored locally on your computer)
    - Track your total sales on the flea market
    - Track how many times you play on each map
- **Timers** shows elapsed raid time, the PMC run-through countdown, and when your Scav will be ready. A floating raid timer is available in Settings.

## Installation

Head on over to the [latest release](https://github.com/the-hideout/TarkovMonitor/releases/latest) page for this project. Once you are there, you'll see an `Assets` section and you'll want to download the `TarkovMonitor.zip` link:

<img width="845" alt="Screenshot 2023-08-10 at 7 58 36 PM" src="https://github.com/the-hideout/TarkovMonitor/assets/23362539/86fbb000-25a3-4d71-bf39-45d622d61e8e">

Once downloaded, extract the zip and run the `TarkovMonitor.exe` executable included within the bundle. Enjoy!

## Setup

### Plan a squad raid

1. Open the **Team** link from **Connections** on Overview, or **Open team** from **Squad plan**. Sign in, create or join your team, and share the invite link in TarkovTracker in your browser.
2. In TarkovTracker’s API settings, create a token that includes **Team Progress** alongside the progress permissions you use. Import and assign it to your EFT profile in TarkovMonitor **Settings**. The squad checklist reads the team for that token’s game mode.
3. Pin the quests for your raid, then copy the plan code for your teammates to import. Copy a new code after changing the shared task list. The code contains quest IDs and game mode. Squad progress updates from TarkovTracker about once a minute while the plan is open. The completion feed shows when Monitor first observed a change.
4. Open an objective from the plan to see where to go in the browser map. Enable Tracker’s team map layer for teammates’ objectives. **Mark complete** in the plan writes to the active linked profile after confirmation. TarkovMonitor also syncs quest changes it reads from the game logs.

### Sound cues

Open **Sounds** to choose an output device, set the volume and select a cue for each event. Each event offers a simple tone, English or Russian radio, a custom MP3, or Off. Preview a cue before your next raid.

The radio modes play built-in placeholders until language-specific clips are available. **Open radio folder** opens the local folder for finished MP3s. Place English clips under `en` and Russian clips under `ru`, for example `en/scav_available.mp3`. Enable **Vary radio cues** to include alternates such as `en/scav_available-2.mp3`. Radio files should already include the desired voice processing.

The supported filenames are `scav_available.mp3`, `match_found.mp3`, `raid_starting.mp3`, `runthrough_over.mp3`, `restart_failed_tasks.mp3`, `quest_items.mp3`, `air_filter_on.mp3` and `air_filter_off.mp3`.

### Quest Tracking with TarkovTracker

[Tarkov Tracker](https://tarkovtracker.org) is a free website that allows you to track your quest progress. Once you log in to create a Tarkov Tracker account, you can share your quest progress with other tools (including TarkovMonitor) by creating an API token. Navigate to the [Tarkov Tracker settings page](https://tarkovtracker.org/settings), click the `create a token` button, and create a token that has permissions to `get progression` and `write progression`. You can give the token any name you want, but if you're creating it for Tarkov Monitor, it makes sense to name it `Tarkov Monitor`. Then click the `create token` button and click the token's copy button. Do not try to manually highlight the displayed token and copy it; some of the displayed token's characters are obfuscated with asterisks (*). Once you've copied the token, paste it in the Tarkov Tracker API token box in Tarkov Monitor settings and click the `Test Token` button. If you see a pop up indicating success, Tarkov Tracker is ready to start automatically updating your progress on Tarkov Tracker.

Tarkov Tracker only automatically marks a quest as complete if it's running when the quest is completed. If you already completed a bunch of quests prior to running Tarkov Monitor, see [the below section on how to read past progress](#ive-installed-and-run-tarkovmonitor-why-hasnt-it-marked-all-my-completed-quests-as-complete).

### Tarkov.dev Website Integration

The [Tarkov.dev website](https://tarkov.dev) has a "remote control" feature that allows the user to navigate to different pages in a browser window by using a different device. The original use case for this was to have the Tarkov.dev website open on a second monitor as you're playing the game and then using your cellphone as the remote control to load different pages on the website shown on the monitor without having to alt+tab out of the game.

TarkovMonitor can act as the "control" device, which allows it to do things like opening the corresponding map page on the website when you're loading into a raid and show your position (and rotation) on the map when you take a screenshot. To enable this integration, open the Tarkov.dev website, click the `Click to connect` button in the lower left, copy the `ID for remote control` shown in that box, and paste it in the Tarkov Monitor remote id settings. If you keep your browser window open, Tarkov Monitor should be set to control the Tarkov.dev site. Note that if you reload the Tarkov.dev site (including by restarting your browser), you'll need to click the `Click to connect` button again, but the remote code should remain the same.

## FAQ

### How does TarkovMonitor work?

TarkovMonitor simply watches the log files that the game creates as it's running. Certain log messages correspond with particular events, so it's possible to automatically read some game events from these log files.

### I've installed and run TarkovMonitor, why hasn't it marked all my completed quests as complete?

TarkovMonitor only monitors new logs as they are being written while the app is running. Therefore, it doesn't automatically update quest progress that was made prior to the app running. It will, however, still mark quests as complete going forward while the app is running.

To update progress from previous logs, open **Settings**, then select **Read past logs** under **Logs folder**. Choose a starting point for the correct profile and wipe. TarkovMonitor reads from that point onward and updates the profile’s quest progress.

### Is TarkovMonitor a cheat?

We don't have any official word from BSG, but it would be silly for TarkovMonitor to be considered a cheat. It doesn't do anything while players are in-raid because the logs aren't updated while a raid is in-progress. Moreover, the application is simply reading the logs that are written to your computer.

### Can TarkovMonitor update my hideout build progress on Tarkov Tracker?

Unfortunately, there are no log events for when you build hideout stations, so TarkovMonitor cannot automatically mark them as built.

### Does TarkovMonitor update my PMC level on Tarkov Tracker?

PMC level information is not logged by the game, so Tarkov Monitor cannot update it in Tarkov Tracker.

### What is the "Tarkov.dev Website Remote" option for?

The Tarkov.dev website has a feature that allows the user to "control" the website using another device. The typical use case is for someone to have the Tarkov.dev website loaded in a browser on their second monitor and then use their phone as the second device to load pages on the website without having to alt+tab out of the game. TarkovMonitor can act as the remote device and do things like load the Tarkov.dev map page for the map you're loading into a raid on. Linking the remote also enables showing your position on the Tarkov.dev map when you take a screenshot. You have two options for connecting Tarkov Monitor to the tarkov.dev website: 
- If you don't have any other device acting as the remote for the tarkov.dev website, you can simply click the "connect" button in Tarkov Monitor settings to generate a remote code, launch the tarkov.dev website in a browser, and connect the tarkov.dev website to that remote code.
- If you want to use the remote code already generated by the tarkov.dev website, just open the Tarkov.dev website in your browser, click the "Click to connect" box in the lower left, and then copy and paste that code into the Remote ID setting box in Tarkov Monitor. You can click on the code to copy it to your clipboard.

### What is the "Submit Queue Time Data" option for?

When enabled, TarkovMonitor will submit the amount of time it takes to queue for a raid to Tarkov.dev. The information is sent anonymously and only the following pieces of information are sent and saved: the map, the time it took to find a raid, and whether the raid was for PMC or scav.

## Trouble Shooting

If the app won't launch and you see an "invalid WebView2 installation" error (sometimes accompanied by "The system cannot find the file specified"), you're likely hitting a known WebView2 issue.

Follow the solution here: [Error on launching program (invalid WebView2 installation) #22 — solution comment](https://github.com/the-hideout/TarkovMonitor/issues/22#issuecomment-3443766675)

## Generate a Scav voiceline

Run the PowerShell CLI from the repository root. Use `-ConfigureKey` to save a key encrypted for your Windows user. The CLI uses `OPENROUTER_API_KEY` from the current session when you have no saved key.

```powershell
.\tools\New-ScavVoiceline.ps1 -ConfigureKey
.\tools\New-ScavVoiceline.ps1 -Prompt 'Ready to go.' -ReferencePath C:\Audio\scav.wav
.\tools\New-ScavVoiceline.ps1 -Prompt 'Ready to go.' -Model elevenlabs/eleven-v4-turbo -Voice adam
```

The reference path accepts a WAV or MP3 and defaults to `artifacts\voicelines\scav-reference.wav`. Pass `-ReferenceTranscript` if you know the exact words in the clip. The sample reference is [Tarkov Scav 4 Story](https://www.myinstants.com/en/instant/tarkov-scav-4-story-64181/).

The default reference model is `fish-audio/s3-pro:free`. Use `-Model fish-audio/s2.1-pro` for the paid reference model. Eleven v4 Turbo takes a built-in voice or a custom ElevenLabs voice ID connected through OpenRouter BYOK. [OpenRouter voice reference guide](https://openrouter.ai/docs/guides/overview/multimodal/tts#voice-cloning) · [ElevenLabs integration guide](https://openrouter.ai/blog/announcements/elevenlabs-on-openrouter/#tips-for-your-first-requests)

Each generation writes an MP3 to `artifacts\voicelines` or your `-OutputDirectory`. Filenames begin with a unique ID and UTC timestamp, followed by up to 64 characters of the sanitized prompt. The CLI prints the resulting path.

## Credits

The Overview game mode icons come from [TarkovTracker](https://github.com/tarkovtracker-org/TarkovTracker/tree/main/public/img/game-modes) under its [GPL-3.0 license](https://github.com/tarkovtracker-org/TarkovTracker/blob/main/LICENSE.md).
