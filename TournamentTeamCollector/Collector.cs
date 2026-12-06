using NeoSmart.Caching.Sqlite;
using ShowdownReplayScouter.Core.Data;
using TournamentParser.Data;
using TournamentParser.Parser;
using TournamentParser.ThreadCollector;
using TournamentParser.Util;
using Scouter = ShowdownReplayScouter.Core.ReplayScouter.ShowdownReplayScouter;

namespace TournamentTeamCollector
{
    public static class ExitCodes
    {
        public const int Done = 0;
        public const int Error = 1;
        /// <summary>Smogon's bot check or an unexpected page (crawl fallback), or the replay server refusing requests.</summary>
        public const int Stopped = 2;
        public const int RequestLimit = 3;
        public const int Usage = 64;
    }

    public static class Collector
    {
        public const string UserAgent = "TournamentTeamCollector (+https://github.com/FullLifeGames/TournamentTeamCollector)";

        /// <summary>
        /// Reads the matches, scouts the replays of every tournament and writes the outputs. Outputs are written only after a
        /// complete run; a run that stops leaves them as they were, and the next run continues from the analysed replays.
        /// </summary>
        /// <param name="replayServer">Sends the replay requests; plain HTTP by default. Tests pass a fake server.</param>
        /// <returns>One of <see cref="ExitCodes"/>.</returns>
        public static async Task<int> RunAsync(RunOptions options, HttpMessageHandler? replayServer = null)
        {
            if (options.Validate() is string invalid)
            {
                Console.Error.WriteLine(invalid);
                return ExitCodes.Usage;
            }

            SQLitePCL.Batteries_V2.Init();

            Dictionary<string, ThreadWithReplays> tournaments;
            MatchFileRun? matchFiles = null;
            try
            {
                // Before the matches: a broken rule or override file stops the run before it reads 440 MB.
                matchFiles = options.MatchFiles ? MatchFileRun.Load(options) : null;
                tournaments = await LoadTournamentsAsync(options, matchFiles?.Matches).ConfigureAwait(false);
                if (tournaments.Count > 0)
                {
                    matchFiles?.Derive();
                }
            }
            catch (Exception e) when (e is SmogonAccessBlockedException or UnexpectedPageException)
            {
                Console.Error.WriteLine(e.Message);
                return ExitCodes.Stopped;
            }
            catch (RequestBudgetExhaustedException e)
            {
                Console.Error.WriteLine(e.Message);
                return ExitCodes.RequestLimit;
            }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException or Newtonsoft.Json.JsonException)
            {
                Console.Error.WriteLine($"{e.Message}; the outputs are left as they were.");
                return ExitCodes.Error;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                return ExitCodes.Error;
            }
            Console.WriteLine($"{tournaments.Count} tournaments with {tournaments.Values.Sum(t => t.Replays.Count)} replays");
            if (tournaments.Count == 0)
            {
                // An empty output would replace every tournament on the site.
                Console.Error.WriteLine("The matches name no tournament; the outputs are left as they were.");
                return ExitCodes.Error;
            }

            using var replayCache = new SqliteCache(FileCacheOptions(options.ReplayDatabasePath));
            var polite = new PoliteHttpMessageHandler(
                new PoliteHttpOptions() { MinDelay = options.RequestDelay },
                replayServer ?? PoliteHttpMessageHandler.CreatePlainHttpHandler()
            );
            using var guard = new ReplayRequestGuard(replayCache, options.MaxRequests, options.MissingReplayRecheck, polite);
            using var logStore = options.LogDatabasePath is string logPath ? new ReplayLogStore(logPath) : null;
            using var logs = logStore is null ? null : new ReplayLogHandler(logStore, guard);
            using var client = new HttpClient((HttpMessageHandler?)logs ?? guard) { Timeout = TimeSpan.FromMinutes(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            ShowdownReplayScouter.Core.Util.Common.HttpClient = client;
            try
            {
                var previous = ScoutedTournaments.Load(options.OutputDirectory);
                var next = new ScoutedTournaments();
                // Removes what it wrote unless committed: a stop or an error leaves the previous outputs as they were.
                using var writer = new OutputWriter(options.OutputDirectory, matchFiles, next);
                await ScoutAsync(tournaments, new Scouter(replayCache), options, writer, guard, previous, next).ConfigureAwait(false);
                await writer.CommitAsync().ConfigureAwait(false);
                Console.WriteLine($"Wrote {tournaments.Count} tournaments with {writer.Teams} teams");
                return ExitCodes.Done;
            }
            catch (Exception) when (guard.StopReason != StopReason.None)
            {
                // Usually an OperationCanceledException, but HttpClient and the scouter's dataflow block may wrap it.
                Console.Error.WriteLine($"{guard.StopMessage} The outputs are left as they were; analysed replays are kept, so the next run continues from there.");
                return guard.StopReason == StopReason.RequestLimit ? ExitCodes.RequestLimit : ExitCodes.Stopped;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                return ExitCodes.Error;
            }
            finally
            {
                Console.WriteLine(guard);
                if (logs != null)
                {
                    Console.WriteLine(logs);
                }
                Console.WriteLine(polite.Statistics);
                ShowdownReplayScouter.Core.Util.Common.HttpClient = null!;
            }
        }

        private static async Task<Dictionary<string, ThreadWithReplays>> LoadTournamentsAsync(RunOptions options, MatchTable? matches)
        {
            if (options.MatchesPath is string matchesPath && File.Exists(matchesPath))
            {
                Console.WriteLine($"Reading the matches from {matchesPath}");
                return TournamentMatches.GroupByThread(TournamentMatches.ReadParserOutput(matchesPath), matches);
            }
            if (options.ParserDatabasePath is string parserDatabasePath)
            {
                if (options.MatchesPath != null)
                {
                    Console.WriteLine($"{options.MatchesPath} does not exist; crawling Smogon instead");
                }
                return TournamentMatches.GroupByThread((await CrawlSmogonAsync(parserDatabasePath, options.MaxRequests).ConfigureAwait(false)).Values, matches);
            }
            throw new FileNotFoundException($"{options.MatchesPath} does not exist", options.MatchesPath);
        }

        /// <summary>
        /// The fallback without a TournamentParser run: crawls Smogon with TournamentParser 3.0 as TournamentParser.Cmd does
        /// (plain HTTP, a headless Chromium for the bot check, polite requests), keeping the crawl state in the given database.
        /// After the first run only changes are read. Never point it at a database that a TournamentParser job writes at the
        /// same time.
        /// </summary>
        /// <summary>
        /// A cache in a file, without NeoSmart's scan for expired entries (at start and every 30 minutes by default). On the
        /// 6.5 GB replay cache under the job's MemoryMax of 4G, each scan read the whole file from disk and took most of the
        /// 30 minutes: on 2026-11-28 the run scouted 89 threads in six hours instead of about 750. Reads skip expired entries
        /// anyway; they only stay in the file until written again.
        /// </summary>
        public static SqliteCacheOptions FileCacheOptions(string path) =>
            new() { MemoryOnly = false, CachePath = path, CleanupInterval = null };

        private static async Task<IDictionary<string, User>> CrawlSmogonAsync(string parserDatabasePath, int maxRequests)
        {
            Console.WriteLine($"Crawling Smogon with TournamentParser, crawl state in {parserDatabasePath}");
            var smogon = new PoliteHttpMessageHandler();
            TournamentParser.Util.Common.HttpClient = PoliteHttpMessageHandler.CreateClient(smogon);
            try
            {
                using var parserCache = new SqliteCache(FileCacheOptions(parserDatabasePath));
                var parser = new SmogonParser(parserCache, new CollectorOptions() { MaxRequests = maxRequests });
                return await parser.GetMatchesForUsers().ConfigureAwait(false);
            }
            finally
            {
                Console.WriteLine("Smogon " + smogon.Statistics);
                // Closes the browser
                TournamentParser.Util.Common.HttpClient.Dispose();
            }
        }

        /// <summary>
        /// Replays per call of the scouter. The scouter keeps the replays it analyses in memory and writes them to the cache only
        /// when the call completes: a run that stops in the middle of a large tournament keeps the chunks before the stop, so the
        /// next run continues there instead of downloading the whole tournament again (and never getting past it when it holds
        /// more replays than the request limit allows).
        /// </summary>
        public const int ReplaysPerScoutingCall = 20;

        /// <summary>
        /// Scouts the tournaments in the order of output.json, or takes over their teams from the last run where
        /// <paramref name="previous"/> allows it, and hands each to the writer right away, then lets go of its teams: a run
        /// holds the teams of one tournament at a time. Records in <paramref name="next"/> the tournaments the next run can
        /// take over.
        /// </summary>
        private static async Task ScoutAsync(Dictionary<string, ThreadWithReplays> tournaments, Scouter scouter, RunOptions options, OutputWriter writer,
            ReplayRequestGuard guard, ScoutedTournaments previous, ScoutedTournaments next)
        {
            var now = options.Clock.GetUtcNow();
            var caughtUp = await CatchUpAsync(tournaments, scouter, options, guard, previous, now).ConfigureAwait(false);
            var count = 1;
            var takenOver = 0;
            foreach (var (id, tournament) in tournaments.OrderBy(kv => kv.Value.Name, OutputWriter.NameOrder))
            {
                var progress = $"{tournament.Name} ({count}/{tournaments.Count})";
                if (!caughtUp.Contains(id) && previous.TakeOver(id, tournament, options.OutputDirectory, now, next) is List<Team> previousTeams)
                {
                    tournament.ScoutingResult = new ApiScoutingResult() { Teams = previousTeams };
                    takenOver++;
                    Console.WriteLine($"Took over {previousTeams.Count} teams from the last run for: {progress}");
                }
                else
                {
                    await ScoutTournamentAsync(id, tournament, scouter, options, guard, now, next, progress).ConfigureAwait(false);
                }
                await writer.AddAsync(id, tournament).ConfigureAwait(false);
                tournament.ScoutingResult = null;
                count++;
            }
            Console.WriteLine($"Took over {takenOver} tournaments from the last run, scouted {tournaments.Count - takenOver}");
        }

        /// <summary>
        /// Scouts the tournaments whose teams an older ShowdownReplayScouter made, newest first, until
        /// <see cref="RunOptions.CatchUpRequests"/> requests are sent, and returns them: their replays are then in the replay
        /// database as the current scouter reads them, with the Game details, and the run scouts them from there in the
        /// order of output.json instead of taking them over. The results are not kept: a run holds the teams of one
        /// tournament at a time.
        /// </summary>
        private static async Task<HashSet<string>> CatchUpAsync(Dictionary<string, ThreadWithReplays> tournaments, Scouter scouter, RunOptions options,
            ReplayRequestGuard guard, ScoutedTournaments previous, DateTimeOffset now)
        {
            var caughtUp = new HashSet<string>(StringComparer.Ordinal);
            var behind = previous.Behind(tournaments, now);
            if (behind.Count == 0)
            {
                return caughtUp;
            }
            var stop = guard.StopToken;
            var sent = guard.Sent;
            foreach (var id in behind)
            {
                if (guard.Sent - sent >= options.CatchUpRequests)
                {
                    break;
                }
                var tournament = tournaments[id];
                Console.WriteLine($"Catching up the {tournament.Replays.Count} replays of: {tournament.Name}");
                try
                {
                    foreach (var chunk in tournament.Replays.Chunk(ReplaysPerScoutingCall))
                    {
                        await scouter.ScoutReplaysAsync(new ScoutingRequest()
                        {
                            Links = chunk.Select(replay => new Uri(replay)).ToList(),
                            MaxConcurrentReplayAnalysis = options.MaxConcurrentReplayAnalysis,
                            Grouped = false,
                        }, stop).ConfigureAwait(false);
                    }
                    caughtUp.Add(id);
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"Error on thread: {tournament.Name}: {e.Message}");
                }
            }
            Console.WriteLine($"Caught up {caughtUp.Count} tournaments of an older ShowdownReplayScouter with {guard.Sent - sent} requests; "
                + $"{behind.Count - caughtUp.Count} are taken over as they are, until a later run catches them up");
            return caughtUp;
        }

        /// <summary>
        /// Sets the tournament's scouting result, and records it in <paramref name="next"/> if the cache answered all its
        /// replays: what the server answers can still change. Leaves the result unset after an error on the thread.
        /// </summary>
        private static async Task ScoutTournamentAsync(string id, ThreadWithReplays tournament, Scouter scouter, RunOptions options,
            ReplayRequestGuard guard, DateTimeOffset now, ScoutedTournaments next, string progress)
        {
            var stop = guard.StopToken;
            Console.WriteLine($"Scouting {tournament.Replays.Count} replays for: {progress}");
            try
            {
                var sent = guard.Sent;
                var knownMissing = guard.KnownMissing;
                var teams = new List<Team>();
                foreach (var chunk in tournament.Replays.Chunk(ReplaysPerScoutingCall))
                {
                    var scoutingResult = await scouter.ScoutReplaysAsync(new ScoutingRequest()
                    {
                        Links = chunk.Select(replay => new Uri(replay)).ToList(),
                        MaxConcurrentReplayAnalysis = options.MaxConcurrentReplayAnalysis,
                        // Merged below over the whole tournament, as one grouped request would.
                        Grouped = false,
                    }, stop).ConfigureAwait(false);
                    // A replay that is gone yields a team without replay and Pokémon.
                    teams.AddRange(scoutingResult?.Teams.Where(team => team.IsValid()) ?? []);
                }
                // The same team in several replays of the tournament becomes one team with all of them.
                var merged = scouter.TeamMerger.MergeTeams(teams).ToList();
                tournament.ScoutingResult = new ApiScoutingResult() { Teams = merged };
                Console.WriteLine($"Scouted {merged.Count} teams for: {progress}");
                if (guard.Sent == sent)
                {
                    // Gone replays are asked for again after a while.
                    next.Record(id, tournament, guard.KnownMissing == knownMissing ? null : now + options.MissingReplayRecheck);
                }
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Error on thread: {tournament.Name}: {e.Message}");
            }
        }
    }
}
