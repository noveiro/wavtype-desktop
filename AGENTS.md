# Installing or updating WavType on Windows

For an installation or upgrade, read https://wavtype.com/install.txt and https://wavtype.com/api/version. Follow the release manifest, even if a search result or an older prompt suggests another version. Stop if the instructions disagree.

- Verify the full Git commit in a clean checkout. Keep local edits and existing builds intact.
- Build the pinned source with the .NET 9 SDK. Avoid legacy installers and Electron update feeds.
- Verify the published WavType.dll product version matches the manifest version followed by a plus sign and the full commit.
- Ask before stopping a running copy, launching the app, or changing shortcuts and startup. After launch, verify the executable path and the version shown in Settings. Report any older process still handling the hotkey.
- Keep credentials private. Users enter provider and desktop keys in Settings themselves.

For development, keep work on the requested branch. The installation pin applies only when preparing a user build.
