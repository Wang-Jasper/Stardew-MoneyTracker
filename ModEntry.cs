using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;

namespace MoneyTracker
{
    /// <summary>
    /// Tracks all shared-wallet money changes in multiplayer and logs them.
    /// Players can query stats via in-game chat commands.
    /// </summary>
    internal sealed class ModEntry : Mod
    {
        /*********
        ** Fields
        *********/

        // -- money tracking --
        private int _lastMoney;
        private readonly List<TransactionRecord> _todayRecords = new();
        private readonly List<DailySummary> _seasonSummaries = new();
        private long _totalIncome;
        private long _totalExpense;
        private int _todayIncome;
        private int _todayExpense;
        private int _todayIncomeTxns;
        private int _todayExpenseTxns;
        private string _logFilePath = "";
        private bool _initialized;
        private Season _currentSeason;

        // -- throttle: merge rapid consecutive changes into one record --
        private int _pendingChange;
        private int _pendingTicks;
        private string _pendingPlayer = "?";
        private string? _pendingLocation; // snapshot of the likely player's location
        private const int ThrottleTicks = 5; // ~83ms at 60fps

        // -- timezone (UTC+8) --
        private static readonly TimeZoneInfo ChinaTimeZone =
            TimeZoneInfo.FindSystemTimeZoneById(
                OperatingSystem.IsWindows() ? "China Standard Time" : "Asia/Shanghai");
        private static DateTime ChinaNow =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, ChinaTimeZone);

        // -- chat command polling --
        private object? _lastProcessedMsg; // reference to last handled chat command message
        private readonly StringBuilder _chatSb = new(); // reused for chat snippet concat
        private readonly StringBuilder _playerSb = new(); // reused for player name building

        // -- log file management --
        private const long MaxLogFileSize = 10 * 1024 * 1024; // 10 MB
        private const int MaxLogFiles = 10;
        private StreamWriter? _logWriter;
        private long _logBytesWritten; // tracked in memory to avoid stat() calls

        /*********
        ** Public methods
        *********/

        public override void Entry(IModHelper helper)
        {
            helper.Events.GameLoop.SaveLoaded += this.OnSaveLoaded;
            helper.Events.GameLoop.DayStarted += this.OnDayStarted;
            helper.Events.GameLoop.DayEnding += this.OnDayEnding;
            helper.Events.GameLoop.UpdateTicked += this.OnUpdateTicked;
            helper.Events.GameLoop.ReturnedToTitle += this.OnReturnedToTitle;

            this.Monitor.Log("MoneyTracker loaded! Use chat commands: !money !today !log !season !help", LogLevel.Info);
        }

        /*********
        ** Private methods
        *********/

        /// <summary>Reset everything when a save is loaded.</summary>
        private void OnSaveLoaded(object? sender, SaveLoadedEventArgs e)
        {
            this.CloseLogWriter();

            this._lastMoney = Game1.player.Money;
            this._todayRecords.Clear();
            this._seasonSummaries.Clear();
            this._totalIncome = 0;
            this._totalExpense = 0;
            this._todayIncome = 0;
            this._todayExpense = 0;
            this._todayIncomeTxns = 0;
            this._todayExpenseTxns = 0;
            this._pendingChange = 0;
            this._pendingTicks = 0;
            this._pendingPlayer = "?";
            this._pendingLocation = null;
            this._lastProcessedMsg = null;
            this._logBytesWritten = 0;
            this._currentSeason = Game1.season;

            // create log directory
            string logDir = Path.Combine(this.Helper.DirectoryPath, "Logs");
            Directory.CreateDirectory(logDir);

            // purge old logs if there are too many
            this.CleanOldLogs();

            var now = ChinaNow;
            string farmName = Game1.player.farmName.Value ?? "Farm";
            string timestamp = now.ToString("yyyyMMdd_HHmmss");
            this._logFilePath = Path.Combine(logDir, $"MoneyLog_{farmName}_{timestamp}.txt");

            this.AppendToLog($"=== MoneyTracker Log ===");
            this.AppendToLog($"Farm: {farmName}");
            this.AppendToLog($"Start: {now:yyyy-MM-dd HH:mm:ss}");
            this.AppendToLog($"Initial: {Game1.player.Money:N0}g");
            this.AppendToLog($"=========================");
            this.AppendToLog("");

            this._initialized = true;
            this.Monitor.Log($"MoneyTracker initialized. Log: {this._logFilePath}", LogLevel.Info);
        }

        /// <summary>Reset daily stats at the start of each day.</summary>
        private void OnDayStarted(object? sender, DayStartedEventArgs e)
        {
            if (!this._initialized) return;

            this._lastMoney = Game1.player.Money;
            this._todayRecords.Clear();
            this._todayIncome = 0;
            this._todayExpense = 0;
            this._todayIncomeTxns = 0;
            this._todayExpenseTxns = 0;
            this._pendingChange = 0;
            this._pendingTicks = 0;
            this._pendingPlayer = "?";
            this._pendingLocation = null;
            this._lastProcessedMsg = null;

            // clear season summaries when a new season starts
            if (Game1.season != this._currentSeason)
            {
                this._seasonSummaries.Clear();
                this._currentSeason = Game1.season;
            }

            string seasonName = GetSeasonName(Game1.season);
            this.AppendToLog($"--- [{ChinaNow:HH:mm:ss}] Day {Game1.dayOfMonth} ({seasonName}) Start | Balance: {Game1.player.Money:N0}g ---");
        }

        /// <summary>Write end-of-day summary when the player sleeps.</summary>
        private void OnDayEnding(object? sender, DayEndingEventArgs e)
        {
            if (!this._initialized) return;

            // flush any pending change before we summarize
            this.FlushPendingChange();

            // save daily summary for season report
            this._seasonSummaries.Add(new DailySummary(
                Day: Game1.dayOfMonth,
                Season: Game1.season,
                Income: this._todayIncome,
                Expense: this._todayExpense,
                EndBalance: Game1.player.Money
            ));

            int netValue = this._todayIncome - this._todayExpense;
            string net = netValue >= 0 ? $"+{netValue:N0}" : $"{netValue:N0}";

            this.AppendToLog($">>> [{ChinaNow:HH:mm:ss}] EOD: Income +{this._todayIncome:N0}g | Expense -{this._todayExpense:N0}g | Net {net}g | Balance {Game1.player.Money:N0}g");
            this.AppendToLog("");
            this.FlushLogWriter();
        }

        /// <summary>Clean up when returning to title screen.</summary>
        private void OnReturnedToTitle(object? sender, ReturnedToTitleEventArgs e)
        {
            this.CloseLogWriter();
            this._initialized = false;
        }

        /// <summary>Per-tick: detect money changes and poll chat commands.</summary>
        private void OnUpdateTicked(object? sender, UpdateTickedEventArgs e)
        {
            if (!this._initialized || !Context.IsWorldReady)
                return;

            int currentMoney = Game1.player.Money;

            // money changed — accumulate and restart throttle timer
            if (currentMoney != this._lastMoney)
            {
                int change = currentMoney - this._lastMoney;
                this._lastMoney = currentMoney;

                this._pendingChange += change;
                var (name, loc) = this.GuessActivePlayerAndLocation();
                this._pendingPlayer = name;
                this._pendingLocation = loc;
                this._pendingTicks = ThrottleTicks;
            }

            // tick down throttle, flush when it expires
            if (this._pendingTicks > 0)
            {
                this._pendingTicks--;
                if (this._pendingTicks == 0 && this._pendingChange != 0)
                {
                    this.FlushPendingChange();
                }
            }

            // poll chat commands (~every 2 seconds)
            if (e.IsMultipleOf(120))
            {
                this.CheckChatCommands();
            }
        }

        /// <summary>Commit the accumulated money change as a single transaction record.</summary>
        private void FlushPendingChange()
        {
            if (this._pendingChange == 0) return;

            int change = this._pendingChange;
            string player = this._pendingPlayer;
            string? location = this._pendingLocation;
            this._pendingChange = 0;
            this._pendingPlayer = "?";
            this._pendingLocation = null;

            string type;
            string context = this.GuessTransactionContext(change, location);

            if (change > 0)
            {
                type = "Income";
                this._todayIncome += change;
                this._totalIncome += change;
                this._todayIncomeTxns++;
            }
            else
            {
                type = "Expense";
                int absChange = -change; // already negative, just negate
                this._todayExpense += absChange;
                this._totalExpense += absChange;
                this._todayExpenseTxns++;
            }

            string realTime = ChinaNow.ToString("HH:mm:ss");
            string gameTime = $"{Game1.timeOfDay / 100:D2}:{Game1.timeOfDay % 100:D2}";
            string sign = change > 0 ? "+" : "";
            string who = string.IsNullOrEmpty(context) ? player : $"{player}_{context}";
            string logLine = $"[{realTime}|{gameTime}] {who} | {type}: {sign}{change:N0}g | Bal: {Game1.player.Money:N0}g";

            this._todayRecords.Add(new TransactionRecord(
                RealTime: realTime,
                GameTime: gameTime,
                Player: player,
                Amount: change,
                Context: context,
                Balance: Game1.player.Money
            ));

            this.AppendToLog(logLine);
            this.FlushLogWriter(); // flush each transaction
            this.Monitor.Log(logLine, change > 0 ? LogLevel.Info : LogLevel.Warn);
        }

        /// <summary>Identify who likely caused the money change, and snapshot their location.</summary>
        private (string Name, string? Location) GuessActivePlayerAndLocation()
        {
            try
            {
                // count remotes and remember first two, avoiding List allocation
                Farmer? first = null, second = null;
                int remoteCount = 0;

                foreach (var farmer in Game1.getOnlineFarmers())
                {
                    if (farmer == null || farmer.IsLocalPlayer)
                        continue;
                    remoteCount++;
                    if (remoteCount == 1) first = farmer;
                    else if (remoteCount == 2) second = farmer;
                }

                // no remote players — Host is acting
                if (remoteCount == 0)
                {
                    string? hostLoc = Game1.player.currentLocation?.Name;
                    return ($"Host@{hostLoc ?? "?"}", hostLoc);
                }

                // single remote player
                if (remoteCount == 1)
                {
                    string? rLoc = first!.currentLocation?.Name;
                    return ($"{first.Name}@{rLoc ?? "?"}", rLoc);
                }

                // 2+ remote players — build "Name@Loc/Name@Loc" for all
                var sb = _playerSb;
                sb.Clear();
                sb.Append(first!.Name).Append('@').Append(first.currentLocation?.Name ?? "?");
                sb.Append('/').Append(second!.Name).Append('@').Append(second.currentLocation?.Name ?? "?");

                // append any remaining (3rd+)
                if (remoteCount > 2)
                {
                    int idx = 0;
                    foreach (var farmer in Game1.getOnlineFarmers())
                    {
                        if (farmer == null || farmer.IsLocalPlayer) continue;
                        idx++;
                        if (idx <= 2) continue; // already added
                        sb.Append('/').Append(farmer.Name).Append('@').Append(farmer.currentLocation?.Name ?? "?");
                    }
                }

                return (sb.ToString(), null);
            }
            catch
            {
                return ("?", null);
            }
        }

        /// <summary>Best-effort guess at the transaction context (shop, location, etc.).</summary>
        private string GuessTransactionContext(int change, string? loc)
        {
            // multiple players — positions already shown in player field
            if (loc == null)
                return "";

            // #1: shop menu is open — only useful when Host is the actor
            var menu = Game1.activeClickableMenu;
            if (menu is ShopMenu shopMenu)
                return shopMenu.ShopId ?? "Unknown";

            if (menu is GameMenu)
                return "GameMenu";

            // #2: shipping bin payout (always happens around 6:00-6:20)
            if (Game1.timeOfDay >= 600 && Game1.timeOfDay <= 620 && change > 0)
                return "Shipping Bin";

            // #3: map location name to a human-friendly context
            return MapLocationContext(loc, change);
        }

        /// <summary>Map a location name to a friendly context string.</summary>
        private static string MapLocationContext(string loc, int change)
        {
            // --- mines / combat ---
            if (loc is "UndergroundMine" or "Mine" or "SkullCave" || loc.Contains("Mine"))
                return "Mine";
            if (loc is "Caldera" || loc.StartsWith("Volcano"))
                return "Volcano";
            if (loc == "BugLand")
                return "Mutant Bug Lair";

            // --- ginger island ---
            if (loc.StartsWith("Island") || loc is "CaptainRoom" or "LeoTreeHouse")
                return "Ginger Island";

            // --- farm ---
            if (loc is "Farm" or "FarmHouse" or "FarmCave" or "Greenhouse" ||
                loc.StartsWith("Cellar") || loc.Contains("Farm"))
                return "Farm";

            // --- NPC shops / buildings (expense-only contexts first) ---
            if (loc is "ScienceHouse" or "SebastianRoom")
                return change < 0 ? "Robin (Build)" : loc;
            if (loc is "Hospital" or "HarveyRoom")
                return "Clinic";
            if (loc == "JojaMart")       return "JojaMart";
            if (loc == "ArchaeologyHouse") return "Museum";
            if (loc is "WizardHouse" or "WizardHouseBasement")
                return "Wizard";
            if (loc == "BoatTunnel")     return "Willy";

            // --- shared NPC shops ---
            if (loc == "FishShop")       return "Willy";
            if (loc is "SeedShop" or "Sunroom") return "Pierre";
            if (loc == "AnimalShop")     return "Marnie";
            if (loc == "Blacksmith")     return "Clint";
            if (loc == "AdventureGuild") return "Guild";
            if (loc == "Saloon")         return "Saloon";
            if (loc == "Sewer")          return change < 0 ? "Krobus" : "Sewer";
            if (loc == "MovieTheater")   return "Movie Theater";
            if (loc == "QiNutRoom")      return "Qi Walnut Room";
            if (loc == "CommunityCenter") return "Community Center";

            // --- desert ---
            if (loc is "Desert" or "SandyHouse")
                return change < 0 ? "Sandy" : "Desert";
            if (loc == "Club")
                return change < 0 ? "Casino" : "Desert";

            // --- outdoors ---
            if (loc is "Beach" or "BeachNightMarket") return "Beach";
            if (loc is "Forest" or "Woods")           return "Forest";
            if (loc is "Mountain" or "Railroad" or "Backwoods" or "BusStop") return "Mountain";
            if (loc == "Town")                        return "Town";

            // --- fallback: just use the raw location name ---
            return loc;
        }

        /// <summary>Scan new chat messages for ! commands.</summary>
        private void CheckChatCommands()
        {
            if (Game1.chatBox == null) return;

            var messages = Game1.chatBox.messages;
            if (messages == null || messages.Count == 0) return;

            int currentCount = messages.Count;
            int scanLimit = Math.Min(currentCount, 10);

            // reverse-scan to find where the last processed command sits.
            // Everything above that index is "new".
            int startIdx = currentCount - scanLimit; // oldest we'll look at
            for (int i = currentCount - 1; i >= startIdx; i--)
            {
                if (messages[i] == this._lastProcessedMsg)
                {
                    startIdx = i + 1; // new messages begin right after it
                    break;
                }
            }

            // no new messages after last processed command
            if (startIdx >= currentCount) return;

            // forward-scan from startIdx to process new commands in order.
            for (int i = startIdx; i < currentCount; i++)
            {
                var msg = messages[i];
                if (msg?.message == null || msg.message.Count == 0) continue;

                // concat all snippets into a single string
                var sb = _chatSb;
                sb.Clear();
                foreach (var snippet in msg.message)
                {
                    if (snippet.message != null)
                        sb.Append(snippet.message);
                }

                if (sb.Length == 0) continue;

                // extract command text
                string fullText = sb.ToString().Trim();
                string cmdText = fullText;

                // handle "PlayerName: !cmd" format
                int colonIdx = fullText.IndexOf(':');
                if (colonIdx >= 0 && colonIdx < fullText.Length - 1)
                {
                    cmdText = fullText.Substring(colonIdx + 1).Trim();
                }

                // must start with '!'
                if (cmdText.Length < 2 || cmdText[0] != '!')
                    continue;

                string cmdLower = cmdText.ToLower();

                if (cmdLower == "!money")
                    this.CmdMoney();
                else if (cmdLower == "!today")
                    this.CmdToday();
                else if (cmdLower == "!log")
                    this.CmdLog();
                else if (cmdLower == "!season")
                    this.CmdSeason();
                else if (cmdLower == "!help")
                    this.CmdHelp();

                // remember & skip over any reply messages we just added
                this._lastProcessedMsg = msg;
                currentCount = messages.Count;
            }
        }

        /*********
        ** Chat Commands
        *********/

        /// <summary>Send an info message to the local chat box.</summary>
        private void SendChat(string message)
        {
            Game1.chatBox?.addInfoMessage(message);
        }

        /// <summary>!money — balance + totals</summary>
        private void CmdMoney()
        {
            this.SendChat($"[MoneyTracker] Balance: {Game1.player.Money:N0}g");
            this.SendChat($"  Total Income: +{this._totalIncome:N0}g");
            this.SendChat($"  Total Expense: -{this._totalExpense:N0}g");
            this.SendChat($"  Net: {(this._totalIncome - this._totalExpense):N0}g");
        }

        /// <summary>!today — today's income/expense breakdown</summary>
        private void CmdToday()
        {
            string seasonName = GetSeasonName(Game1.season);
            int net = this._todayIncome - this._todayExpense;
            string netStr = net >= 0 ? $"+{net:N0}" : $"{net:N0}";

            this.SendChat($"[Today] {seasonName} Day {Game1.dayOfMonth}");
            this.SendChat($"  Income: +{this._todayIncome:N0}g ({this._todayIncomeTxns} txns)");
            this.SendChat($"  Expense: -{this._todayExpense:N0}g ({this._todayExpenseTxns} txns)");
            this.SendChat($"  Net: {netStr}g | Balance: {Game1.player.Money:N0}g");
        }

        /// <summary>!log — last 10 transactions today</summary>
        private void CmdLog()
        {
            if (this._todayRecords.Count == 0)
            {
                this.SendChat("[Log] No transactions today.");
                return;
            }

            this.SendChat($"[Log] {this._todayRecords.Count} txns today (last 10):");

            int start = Math.Max(0, this._todayRecords.Count - 10);
            for (int i = start; i < this._todayRecords.Count; i++)
            {
                var record = this._todayRecords[i];
                string sign = record.Amount > 0 ? "+" : "";
                string ctxPart = string.IsNullOrEmpty(record.Context) ? "" : $" | {record.Context}";
                this.SendChat($"  [{record.RealTime}|{record.GameTime}] {record.Player}: {sign}{record.Amount:N0}g{ctxPart}");
            }
        }

        /// <summary>!season — per-day summary for the current season</summary>
        private void CmdSeason()
        {
            string seasonName = GetSeasonName(Game1.season);

            if (this._seasonSummaries.Count == 0)
            {
                this.SendChat($"[{seasonName}] No completed days yet.");
                return;
            }

            long seasonIncome = 0, seasonExpense = 0;
            foreach (var s in this._seasonSummaries)
            {
                seasonIncome += s.Income;
                seasonExpense += s.Expense;
            }
            long seasonNet = seasonIncome - seasonExpense;
            string netStr = seasonNet >= 0 ? $"+{seasonNet:N0}" : $"{seasonNet:N0}";

            this.SendChat($"[{seasonName}] {this._seasonSummaries.Count} days | In: +{seasonIncome:N0}g | Out: -{seasonExpense:N0}g | Net: {netStr}g");

            int seasonStart = Math.Max(0, this._seasonSummaries.Count - 7);
            for (int i = seasonStart; i < this._seasonSummaries.Count; i++)
            {
                var s = this._seasonSummaries[i];
                int dayNet = s.Income - s.Expense;
                string dayNetStr = dayNet >= 0 ? $"+{dayNet:N0}" : $"{dayNet:N0}";
                this.SendChat($"  Day{s.Day}: +{s.Income:N0}g / -{s.Expense:N0}g = {dayNetStr}g");
            }
        }

        /// <summary>!help — list available commands</summary>
        private void CmdHelp()
        {
            this.SendChat("[MoneyTracker] Commands:");
            this.SendChat("  !money - Balance & total income/expense");
            this.SendChat("  !today - Today's summary");
            this.SendChat("  !log   - Recent transactions (last 10)");
            this.SendChat("  !season - Season daily summary");
            this.SendChat("  !help  - Show this help");
        }

        /*********
        ** Helpers
        *********/

        /// <summary>Append a line to the log file. Handles rotation when the file gets too big.</summary>
        private void AppendToLog(string line)
        {
            try
            {
                if (string.IsNullOrEmpty(this._logFilePath))
                    return;

                // rotate if we've hit the size limit
                if (this._logBytesWritten >= MaxLogFileSize)
                {
                    this.CloseLogWriter();
                    this.RotateLogFile();
                }

                // lazy-init writer (no auto-flush; we flush manually at key points)
                if (this._logWriter == null)
                {
                    bool fileExists = File.Exists(this._logFilePath);
                    this._logWriter = new StreamWriter(this._logFilePath, append: true, Encoding.UTF8);
                    if (fileExists)
                        this._logBytesWritten = new FileInfo(this._logFilePath).Length;
                }

                this._logWriter.WriteLine(line);
                this._logBytesWritten += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Failed to write log: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>Close and dispose the log writer.</summary>
        private void CloseLogWriter()
        {
            try
            {
                this._logWriter?.Flush();
                this._logWriter?.Dispose();
            }
            catch { }
            this._logWriter = null;
        }

        /// <summary>Flush log buffer to disk without closing the writer.</summary>
        private void FlushLogWriter()
        {
            try { this._logWriter?.Flush(); }
            catch { }
        }

        /// <summary>Rotate log files: current → .1, .1 → .2, etc. Drops the oldest.</summary>
        private void RotateLogFile()
        {
            try
            {
                // caller (AppendToLog) already closed the writer

                string dir = Path.GetDirectoryName(this._logFilePath)!;
                string name = Path.GetFileNameWithoutExtension(this._logFilePath);
                string ext = Path.GetExtension(this._logFilePath);

                // drop the oldest
                string oldest = Path.Combine(dir, $"{name}.{MaxLogFiles}{ext}");
                if (File.Exists(oldest))
                    File.Delete(oldest);

                // shift .9 → .10, .8 → .9, ... .1 → .2
                for (int i = MaxLogFiles - 1; i >= 1; i--)
                {
                    string src = Path.Combine(dir, $"{name}.{i}{ext}");
                    string dst = Path.Combine(dir, $"{name}.{i + 1}{ext}");
                    if (File.Exists(src))
                        File.Move(src, dst);
                }

                // current → .1
                string firstBackup = Path.Combine(dir, $"{name}.1{ext}");
                if (File.Exists(this._logFilePath))
                    File.Move(this._logFilePath, firstBackup);

                // reset counter; new writer will be created on next write
                this._logBytesWritten = 0;

                this.Monitor.Log($"Log file rotated. Old log archived as .1", LogLevel.Info);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Failed to rotate log: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>Delete old log files if there are too many.</summary>
        private void CleanOldLogs()
        {
            try
            {
                string logDir = Path.Combine(this.Helper.DirectoryPath, "Logs");
                if (!Directory.Exists(logDir)) return;

                // sorted by most recent first
                var logFiles = Directory.GetFiles(logDir, "MoneyLog_*.txt")
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTime)
                    .ToList();

                // keep at most MaxLogFiles*2 total (main + rotated copies)
                int maxTotal = MaxLogFiles * 2;
                if (logFiles.Count > maxTotal)
                {
                    foreach (var oldFile in logFiles.Skip(maxTotal))
                    {
                        oldFile.Delete();
                        this.Monitor.Log($"Cleaned old log: {oldFile.Name}", LogLevel.Debug);
                    }
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Failed to clean old logs: {ex.Message}", LogLevel.Warn);
            }
        }

        private static string GetSeasonName(Season season)
        {
            return season switch
            {
                Season.Spring => "Spring",
                Season.Summer => "Summer",
                Season.Fall => "Fall",
                Season.Winter => "Winter",
                _ => season.ToString()
            };
        }

        /*********
        ** Data models
        *********/

        private readonly record struct TransactionRecord(
            string RealTime,
            string GameTime,
            string Player,
            int Amount,
            string Context,
            int Balance
        );

        private readonly record struct DailySummary(
            int Day,
            Season Season,
            int Income,
            int Expense,
            int EndBalance
        );
    }
}
