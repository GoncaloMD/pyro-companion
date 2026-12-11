# Arena corpus

Scrubbed real `Player.log` files for `ScrubAndCorpusTests.Corpus_logs_parse_cleanly`.

- Make one with `companion scrub [<log>...] --out <file>.log`. It keeps only the entries the parser reads and replaces user ids, player names, session ids, UUIDs, deck names and the install path.
- **Review the file before committing it.** Raw logs are never committed.
- Optional: `<file>.expected.json` beside it (the `parse-arena` output for it) pins the exact records.
- Wanted samples: Bo1, Bo3 with sideboarding, a draft, sealed, Brawl, a concede, a reconnect.
