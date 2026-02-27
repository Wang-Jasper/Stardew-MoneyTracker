# MoneyTracker

A [Stardew Valley](https://www.stardewvalley.net/) mod that tracks all shared-wallet money changes in multiplayer (and single-player), with detailed logging and in-game chat commands.

Built for [SMAPI](https://smapi.io/) 4.0.0+.

## Features

- **Real-time money tracking** — detects every gold change per game tick
- **Smart throttling** — merges rapid consecutive changes (e.g., selling multiple items at once) into a single record (~83ms debounce window)
- **Player & location identification** — shows who likely caused the transaction and where (shop name, mine, shipping bin, etc.)
- **Multiplayer support** — tracks the shared wallet and identifies remote players by name and location
- **Transaction context guessing** — maps 40+ game locations to human-friendly labels (Pierre, Clint, Mine, Ginger Island, etc.)
- **Persistent log files** — writes to `Logs/MoneyLog_<FarmName>_<timestamp>.txt` with automatic rotation (10 MB max per file, up to 10 rotated files)
- **In-game chat commands** — query stats without leaving the game

## Chat Commands

Type these in the in-game chat box:

| Command | Description |
|---------|-------------|
| `!money` | Current balance + total income/expense since save loaded |
| `!today` | Today's income, expense, net, and transaction counts |
| `!log` | Last 10 transactions today with timestamps and context |
| `!season` | Per-day summary for the current season (last 7 days) |
| `!help` | Show available commands |

### Example Output

```
[MoneyTracker] Balance: 125,000g
  Total Income: +200,000g
  Total Expense: -75,000g
  Net: 125,000g
```

```
[Today] Spring Day 15
  Income: +8,500g (3 txns)
  Expense: -2,300g (5 txns)
  Net: +6,200g | Balance: 125,000g
```

## Log File Format

Each transaction is logged as:

```
[14:30:05|09:00] Alice@Pierre_Pierre | Income: +1,500g | Bal: 6,500g
```

- `14:30:05` — real-world time (UTC+8)
- `09:00` — in-game time
- `Alice@Pierre` — player name @ location
- `Pierre` — transaction context (shop/location)
- `Income: +1,500g` — transaction type and amount
- `Bal: 6,500g` — balance after transaction

Day boundaries are marked with start/end summaries:

```
--- [14:30:05] Day 15 (Spring) Start | Balance: 5,000g ---
  ... transactions ...
>>> [23:15:00] EOD: Income +3,000g | Expense -500g | Net +2,500g | Balance 7,500g
```

## Installation

1. Install [SMAPI](https://smapi.io/) (4.0.0 or later)
2. Download the latest release from [Releases](../../releases)
3. Unzip the `MoneyTracker` folder into your `Stardew Valley/Mods/` directory
4. Launch the game through SMAPI

Your `Mods` folder should look like:

```
Mods/
└── MoneyTracker/
    ├── manifest.json
    ├── MoneyTracker.dll
    └── MoneyTracker.deps.json
```

## Building from Source

### Prerequisites

- [.NET 6.0 SDK](https://dotnet.microsoft.com/download/dotnet/6.0)
- [SMAPI 4.0.0+](https://smapi.io/) installed
- Stardew Valley game files

### Steps

1. Clone this repository
2. Copy the required DLLs into the `lib/` folder:

   | DLL | Source |
   |-----|--------|
   | `StardewModdingAPI.dll` | SMAPI install directory |
   | `SMAPI.Toolkit.CoreInterfaces.dll` | SMAPI install directory |
   | `0Harmony.dll` | SMAPI install directory |
   | `Stardew Valley.dll` | Game install directory |
   | `StardewValley.GameData.dll` | Game install directory |
   | `MonoGame.Framework.dll` | Game install directory |
   | `xTile.dll` | Game install directory |

3. Build in Release mode:

   ```bash
   dotnet build -c Release
   ```

4. The output will be in `deploy/MoneyTracker/` — copy this folder to your `Mods/` directory.

## Configuration

All settings are compile-time constants in `ModEntry.cs`:

| Constant | Default | Description |
|----------|---------|-------------|
| `ThrottleTicks` | `5` (~83ms) | Debounce window for merging rapid money changes |
| `MaxLogFileSize` | `10 MB` | Log file size before rotation |
| `MaxLogFiles` | `10` | Max rotated log files to keep |

## Compatibility

- **Stardew Valley**: 1.6+
- **SMAPI**: 4.0.0+
- **Multiplayer**: Fully supported (host-side mod, tracks shared wallet)
- **Platform**: Windows, Linux, macOS

## License

MIT