# Contract fixtures (`ClientMatchRecord` v1)

Example records in the exact JSON the companion uploads (architecture §4). They're the shared test data: parser output is compared against them, and the server code (ingest, inbox, commit) is tested with them, so both sides agree on the format before they're connected.

| File | Source | What it shows |
|---|---|---|
| `arena-ladder-bo3.json` | `arena-log` | Traditional Ladder Bo3, L-W-W; full deck with Arena ids and Scryfall oracle ids; opponent cards seen |
| `mtgo-prelim-opponent-left.json` | `mtgo-gamelog` (+ history, + deck file) | Limited Prelim round 2: game 1 conceded, game 2 opponent timed out → `special: OpponentLeft` |
| `mtgo-history-league-backfill.json` | `mtgo-history` | A league match known only from MTGO's history file: totals, no deck, no play/draw (`completeness` mostly false) |

Built from real matches on the dev machine, then scrubbed: match/event ids are fake (`00000000-…`, `1000000x`), and there are no player names, account ids or log text. Card names and oracle ids are real (public data). Regenerate after a contract change rather than hand-editing.
