# Pyro Companion

A small Windows tray app that logs your **MTG Arena** and **Magic Online** matches into your
[Pyro Ledger](https://pyroledger.com) account as you play.

**Download:** [the latest release](https://github.com/GoncaloMD/pyro-companion/releases/latest) (Windows 10 or 11), or from
[pyroledger.com/companion](https://pyroledger.com/companion). It updates itself.

**Code signing:** free code signing provided by [SignPath.io](https://signpath.io), certificate by
[SignPath Foundation](https://signpath.org) (applied for; until it's in place, releases are unsigned and Windows may
ask you to confirm with **More info → Run anyway**).

## What it does

- Reads the files Arena and MTGO write about your matches, on your computer only: Arena's log; MTGO's game logs,
  match history and deck files.
- Sends each match to your account: event and format, results, play / draw, mulligans, your decklist and
  sideboarding, and the cards your opponents showed.
- Optionally keeps a move-by-move record of every game (with every player name removed) so you can replay it in Pyro Ledger.
- **Never** sends your screen name, your opponents' names, chat, or raw log text. It never plays, clicks or changes
  anything in your games, decks or game accounts.

**The MTGO add-on** (optional, on by default, switch it off in the tray) reads the running MTGO client through
[MTGOSDK](https://github.com/videre-project/MTGOSDK) for what MTGO's files leave out: your exact deck, your
sideboarding and your draws. It attaches to the MTGO process and hooks a few of MTGO's own methods to watch the
match; it never plays, clicks or changes your games or decks. Using third-party tools with MTG Arena or MTGO is your choice, at your own
risk under their terms.

The app shows its terms on first run (`src/Companion.App/Terms.cs`); Pyro Ledger's
[Terms](https://pyroledger.com/terms) and [Privacy Policy](https://pyroledger.com/privacy) apply.

## Building

Needs the .NET 10 SDK (Windows; the MTGO add-on targets `net10.0-windows`).

```powershell
dotnet build Companion.slnx
dotnet test Companion.slnx
```

A local build signs in against a Pyro Ledger dev server (`build/DevSite.props`); `build/pack.ps1 -Public` builds
against pyroledger.com. Packing needs [vpk](https://docs.velopack.io) (`dotnet tool install -g vpk --version 1.2.161`).

**Releases are built by GitHub Actions** (`.github/workflows/build.yml`), never on a PC: every push is built and
tested, and pushing a version tag (`git tag v0.2.0`, `git push origin v0.2.0`) packs that source and publishes it as a
release. A tag with a hyphen (`v0.2.1-rc1`) becomes a pre-release.

| Project | What it is |
|---|---|
| `Companion.App` | The tray app (Avalonia), `PyroCompanion.exe` |
| `Companion.Core` | Sign-in, local storage, the upload pipeline, card data |
| `Companion.Contracts` | The match record sent to the server |
| `Companion.Sources.Arena` | Arena's log reader |
| `Companion.Sources.Mtgo` | MTGO's files: game logs, match history, decks |
| `Companion.MtgoAgent` | The MTGO add-on (a separate process, so MTGO updates can't take the app down) |
| `Companion.Cli` | Developer tools: parse, watch, scrub |

**Raw game files never go in this repo:** they hold account names and ids. `.gitignore` keeps them out; tests that
read real files skip when they aren't there.

## Licence

[Apache License 2.0](LICENSE). Third-party code and libraries are credited in [NOTICE](NOTICE).

Pyro Companion is an independent project and is not affiliated with, endorsed by, or sponsored by Wizards of the
Coast LLC, Hasbro, Inc. or Daybreak Games.
