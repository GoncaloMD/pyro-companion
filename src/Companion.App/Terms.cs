namespace Companion.App;

/// <summary>
/// The first-run terms, shown before anything is read. Bump <see cref="AppRuntime.TermsVersion"/> on any change, so
/// everyone sees them again.
/// </summary>
internal static class Terms
{
    public static readonly string[] Paragraphs =
    [
        "Pyro Companion logs your Magic matches and drafts into your Pyro Ledger account. Before it starts:",
        "What it reads, on this computer only: the files MTG Arena and MTGO write about your matches and drafts (Arena's log; MTGO's game logs, draft logs, match history and deck files) and, if you keep the MTGO add-on on, the running MTGO client, which it attaches to in order to watch your matches and your events' round clock. It never plays, clicks or changes anything in your games, decks or game accounts.",
        "What it sends to your Pyro Ledger account, from the moment a match starts: its event and format, results, games, play / draw, mulligans, sideboarding, your decklist and the cards your opponents showed. For MTGO events with a round clock, with the add-on on: the round, its start and end, and how many matches are still being played. Never your screen name, other players' names, chat, or the text of casual MTGO rooms.",
        "Full game records: unless you turn off \"Keep full game records\" in the tray, every move of each game is recorded on this computer and a copy is uploaded, with all player names removed, so you can replay your games on any device. Your drafts are recorded and uploaded the same way: the packs you saw and the cards you picked. Replays and drafts are kept while their Magic set is recent; older copies may be deleted from our servers, and the files on this computer stay with you. Deleting your Pyro Ledger account deletes them all.",
        "Matches go straight into your events and Open Play; anything the companion can't place, or wants you to check, waits under Needs attention. Your sign-in is stored encrypted for your Windows user; unlink this computer from the tray or from Pyro Ledger's Settings › Companion at any time.",
        "This is beta software: it can miss or misread matches. It's a fan-made tool, not affiliated with or endorsed by Wizards of the Coast; using third-party tools with MTG Arena or MTGO is at your own risk under their terms. It's provided as is, without warranty. Pyro Ledger's Terms of Service and Privacy Policy (pyroledger.com/terms, pyroledger.com/privacy) apply.",
    ];
}
