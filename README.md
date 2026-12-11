# EspiGamba Helper

A Dalamud plugin meant to help Espi Gamba Dealers with annoying tasks

## Marbles

The Marbles tab puts your party into the race that is open in SimpleMarbles. **Add current party members to marbles**
adds everyone who is in your party or alliance at that moment, with the marble count set for players or the one set
for VIPs (1 to 4 each, the VIP tab holds the list). You are left out unless **Add myself too** is ticked.

- Players are sent one every half second, so a full alliance takes about twelve seconds.
- If SimpleMarbles has no race that takes entries, nobody is added and the tab says so. Open one and press again.
- Every press adds the whole party, so press it once per race.

## Stats

The Stats tab keeps a local SQLite database (`stats.db` in the plugin's config folder) of every blackjack round,
scratch game, wheel game and marbles game, and shows the combined profit for a timeframe (last 12 hours by default,
or any range picked with the two date-time selectors).

- **Live recording** subscribes to the game-ended events of SimpleBlackjack, SimpleScratch and SimpleWheel, and to
  the race-ended event of SimpleMarbles. Wheel events name their host. Scratch events do not, so the plugin asks
  SimpleScratch's player list (or its archive) who the player belongs to. A game whose host cannot be found stays
  hidden until an import links it to its archive row.
- **Import from plugins** reads the archives of all four plugins over IPC and adds the games that are not recorded yet.
  Scratch and wheel archives are shared between every dealer on a theme, so every game keeps its dealer and the tab
  only shows the ones the logged-in character hosted. Blackjack has no shared stats and is always shown.
- **Marbles** games are one row each, with all of their races. A race event carries no gil, so after every race the
  plugin asks SimpleMarbles for the game's detail and replaces the row. Gil paid out is what the game owes its players
  (winnings and refunds), handed over or not, so it can be higher than the "Paid out" SimpleMarbles shows until
  everybody is paid. The row is dated by its last finished race and stays marked "(live)" until the game has ended and
  been imported. Only games made by your own characters are kept, and the tab shows the logged-in character's.
