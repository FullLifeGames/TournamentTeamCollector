using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System.Net;

namespace TournamentTeamCollector.Tests
{
    /// <summary>Whole runs against a replay server in memory; no request leaves the process.</summary>
    public class CollectorTests
    {
        private const string Replay = "https://replay.pokemonshowdown.com/smogtours-gen9ou-848010";
        private const string GoneReplay = "https://replay.pokemonshowdown.com/gen8ou-1369777628";
        private const string OtherGoneReplay = "https://replay.pokemonshowdown.com/gen8challengecup1v1-1686010368";

        private TempDirectory _dir = null!;
        private FakeReplayServer _server = null!;
        private RunOptions _options = null!;

        private string Out(string path) => Path.Combine(_options.OutputDirectory, path);

        [SetUp]
        public void SetUp()
        {
            _dir = new TempDirectory();
            Directory.CreateDirectory(_dir.File("parser"));
            Directory.CreateDirectory(_dir.File("out"));
            var fixture = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json"));
            _server = new FakeReplayServer().Serve(Replay + ".json", fixture);
            _options = new RunOptions()
            {
                MatchesPath = _dir.File("parser/output.json"),
                ReplayDatabasePath = _dir.File("ShowdownReplayScouter.db"),
                OutputDirectory = _dir.File("out"),
                RequestDelay = TimeSpan.Zero,
                // One replay at a time, so that a stop always falls on the same request.
                MaxConcurrentReplayAnalysis = 1,
            };
            ParserOutput.Write(_options.MatchesPath, ParserOutput.Users(
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "chansey and lulu", Replay, GoneReplay),
                ParserOutput.Match("3700002", "Another Cup - Finals", "Alice", "Bob", OtherGoneReplay)
            ));
        }

        [TearDown]
        public void TearDown() => _dir.Dispose();

        private void WritePreviousOutputs()
        {
            File.WriteAllText(Out("output.json"), "previous");
            Directory.CreateDirectory(Out("Tournaments"));
            File.WriteAllText(Out("Tournaments/3600000.json"), "previous");
        }

        private void AssertPreviousOutputsUntouched()
        {
            Assert.That(File.ReadAllText(Out("output.json")), Is.EqualTo("previous"));
            Assert.That(File.Exists(Out("Tournaments/3600000.json")), Is.True);
            Assert.That(File.Exists(Out("newOutput.json")), Is.False);
            // Nothing of the stopped run is left behind.
            Assert.That(Directory.GetFileSystemEntries(_options.OutputDirectory).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "output.json", "Tournaments" }));
        }

        [Test]
        public void TheCachesSkipNeoSmartsScanForExpiredEntries()
        {
            var options = Collector.FileCacheOptions(_dir.File("replays.db"));

            Assert.That(options.CleanupInterval, Is.Null);
            Assert.That(options.MemoryOnly, Is.False);
            Assert.That(options.CachePath, Is.EqualTo(_dir.File("replays.db")));
        }

        [Test]
        public async Task WritesTheOutputsOfTheTournaments()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            var output = JObject.Parse(File.ReadAllText(Out("output.json")));
            Assert.That(output.Properties().Select(p => p.Name), Is.EqualTo(new[] { "3700002", "3700001" }), "ordered by name");
            var tournament = output["3700001"]!;
            Assert.That((string?)tournament["n"], Is.EqualTo("Test Open - Round 1"));
            Assert.That((bool?)tournament["l"], Is.True);
            Assert.That(tournament["Replays"]!.Values<string>(), Is.EquivalentTo(new[] { Replay, GoneReplay }));
            var teams = (JArray)tournament["Teams"]!;
            Assert.That(teams, Has.Count.EqualTo(2), "both players of the replay that still exists");
            Assert.That(teams.SelectMany(team => team["Pokemon"]!), Is.Not.Empty);
            Assert.That(output["3700002"]!["Teams"], Is.Empty);

            var justThreads = JObject.Parse(File.ReadAllText(Out("outputJustThreads.json")));
            Assert.That((string?)justThreads["3700001"]!["n"], Is.EqualTo("Test Open - Round 1"));
            Assert.That(File.ReadAllText(Out("Tournaments/outputJustThreads.json")), Is.EqualTo(File.ReadAllText(Out("outputJustThreads.json"))));

            var perTournament = JObject.Parse(File.ReadAllText(Out("Tournaments/3700001.json")));
            Assert.That((JArray)perTournament["Teams"]!, Has.Count.EqualTo(2));
            Assert.That((string?)perTournament["Outputs"]!["Header"], Does.Contain("Test Open - Round 1"));
            Assert.That(File.ReadAllText(Out("Tournaments/3700001.txt")), Does.Contain("Test Open - Round 1"));
            Assert.That(File.Exists(Out("Tournaments/3700002.json")), Is.True);

            var newOutput = JObject.Parse(File.ReadAllText(Out("newOutput.json")));
            Assert.That(newOutput["3700001"]!["ScoutingResult"]!["Outputs"], Is.Not.Null.And.Not.Empty);

            Assert.That(Directory.GetFileSystemEntries(_options.OutputDirectory).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "output.json", "outputJustThreads.json", "newOutput.json", "Tournaments", ScoutedTournaments.FileName, GameDetailsFile.Folder }));
        }

        [Test]
        public async Task KeepsTheGameDetailsOutOfTheOutputsForTheSite()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            foreach (var file in new[] { "output.json", "newOutput.json", "Tournaments/3700001.json" })
            {
                Assert.That(File.ReadAllText(Out(file)), Does.Contain("smogtours-gen9ou-848010").And.Not.Contain("Details"), file);
            }
            var details = JsonFile.Read(Out("GameDetails/3700001.json"));
            Assert.That(details.Properties().Select(p => p.Name), Is.EqualTo(new[] { "smogtours-gen9ou-848010" }));
            var game = details["smogtours-gen9ou-848010"]!;
            Assert.That(((int)game["Turns"]!, (string?)game["End"], (string?)game["Winner"], (bool)game["TeamPreview"]!), Is.EqualTo((21, "forfeit", "p2", true)));
            Assert.That(game["Sides"]!.Select(side => (string?)side["Leads"]![0]), Is.EqualTo(new[] { "Deoxys-Speed", "Gholdengo" }));
            Assert.That(File.Exists(Out("GameDetails/3700002.json")), Is.False, "its only replay is gone");
        }

        [Test]
        public async Task ASecondRunSendsNoRequestForAnalysedOrGoneReplays()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            Assert.That(_server.Requests, Has.Count.EqualTo(3));
            var first = File.ReadAllText(Out("Tournaments/3700001.json"));

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            Assert.That(_server.Requests, Has.Count.EqualTo(3));
            Assert.That(JObject.Parse(File.ReadAllText(Out("Tournaments/3700001.json")))["Teams"], Has.Count.EqualTo(2));
            Assert.That(first, Does.Contain("pitfire"));
        }

        private JObject Scouted() => JObject.Parse(File.ReadAllText(Out(ScoutedTournaments.FileName)));

        /// <summary>Runs twice: the first asks the server for every replay, the second answers them all from the cache.</summary>
        private async Task ScoutTwiceAsync()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
        }

        /// <summary>Runs without the analysed replays, so that each tournament scouted again asks the server; returns what it asked.</summary>
        private async Task<string[]> RunWithoutTheReplaysAsync(int expected = ExitCodes.Done)
        {
            TestFiles.ForgetReplays(_options);
            var before = _server.Requests.Count;
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(expected));
            return _server.Requests.Skip(before).ToArray();
        }

        [Test]
        public async Task ATournamentThatAskedTheServerIsScoutedAgainInTheNextRun()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            Assert.That(Scouted()["Tournaments"], Is.Empty);
            Assert.That(await RunWithoutTheReplaysAsync(), Has.Length.EqualTo(3));
        }

        [Test]
        public async Task ARunTakesOverTheTournamentsThatDidNotChange()
        {
            await ScoutTwiceAsync();

            Assert.That(((JObject)Scouted()["Tournaments"]!).Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "3700001", "3700002" }));
            Assert.That(await RunWithoutTheReplaysAsync(), Is.Empty);
            Assert.That(JObject.Parse(File.ReadAllText(Out("output.json")))["3700001"]!["Teams"], Has.Count.EqualTo(2));
        }

        [Test]
        public async Task TheSameReplaysInAnotherOrderAreTakenOver()
        {
            await ScoutTwiceAsync();
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.Users(
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "chansey and lulu", GoneReplay, Replay),
                ParserOutput.Match("3700002", "Another Cup - Finals", "Alice", "Bob", OtherGoneReplay)
            ));

            Assert.That(await RunWithoutTheReplaysAsync(), Is.Empty);
        }

        [Test]
        public async Task ATournamentWithOtherReplaysIsScoutedAgain()
        {
            await ScoutTwiceAsync();
            _server.Serve(Replay + "2.json", File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json")));
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.Users(
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "chansey and lulu", Replay, GoneReplay),
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "chansey and lulu", Replay + "2"),
                ParserOutput.Match("3700002", "Another Cup - Finals", "Alice", "Bob", OtherGoneReplay)
            ));

            Assert.That(await RunWithoutTheReplaysAsync(), Is.EquivalentTo(new[] { Replay + ".json", GoneReplay + ".json", Replay + "2.json" }));
            var teams = (JArray)JObject.Parse(File.ReadAllText(Out("Tournaments/3700001.json")))["Teams"]!;
            Assert.That(teams.Select(team => team["Replays"]!.Count()), Is.EqualTo(new[] { 2, 2 }));
        }

        [Test]
        public async Task ATournamentWithGoneReplaysIsScoutedAgainAfterTheRecheckTime()
        {
            const string ThirdReplay = Replay + "3";
            _server.Serve(ThirdReplay + ".json", File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json")));
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.Users(
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "chansey and lulu", Replay, GoneReplay),
                ParserOutput.Match("3700002", "Another Cup - Finals", "Alice", "Bob", OtherGoneReplay),
                ParserOutput.Match("3700003", "Third Cup - Finals", "Alice", "Bob", ThirdReplay)
            ));
            await ScoutTwiceAsync();
            Assert.That((string?)Scouted()["Tournaments"]!["3700003"]!["Until"], Is.Null, "no gone replay");

            _options.Clock = new MovedClock(_options.MissingReplayRecheck - TimeSpan.FromDays(1));
            Assert.That(await RunWithoutTheReplaysAsync(), Is.Empty);

            _options.Clock = new MovedClock(_options.MissingReplayRecheck + TimeSpan.FromDays(1));
            Assert.That(await RunWithoutTheReplaysAsync(), Is.EquivalentTo(new[] { Replay + ".json", GoneReplay + ".json", OtherGoneReplay + ".json" }));
        }

        [Test]
        public async Task ANewScouterReadsTheStoredReplaysInsteadOfTheServer()
        {
            _options.LogDatabasePath = _dir.File("ShowdownReplayLogs.db");
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            Assert.That(_server.Requests, Has.Count.EqualTo(3));
            // As after a new scouter: no analysed replay is of use, and every tournament is scouted again.
            File.Delete(Out(ScoutedTournaments.FileName));

            Assert.That(await RunWithoutTheReplaysAsync(), Is.EquivalentTo(new[] { GoneReplay + ".json", OtherGoneReplay + ".json" }), "only the replays the server did not send");

            Assert.That(JObject.Parse(File.ReadAllText(Out("output.json")))["3700001"]!["Teams"], Has.Count.EqualTo(2));
            Assert.That(File.Exists(Out("GameDetails/3700001.json")), Is.True);
        }

        private Dictionary<string, string?> Scouters() =>
            ((JObject)Scouted()["Tournaments"]!).Properties().ToDictionary(p => p.Name, p => (string?)p.Value["Scouter"]);

        [Test]
        public async Task TheTeamsOfAnOlderScouterAreTakenOverUntilTheCatchUpGetsToThemNewestFirst()
        {
            const string ThirdReplay = Replay + "3";
            _server.Serve(ThirdReplay + ".json", File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json")));
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.Users(
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "chansey and lulu", Replay, GoneReplay),
                ParserOutput.Match("3700002", "Another Cup - Finals", "Alice", "Bob", OtherGoneReplay),
                ParserOutput.Match("3700003", "Third Cup - Finals", "Alice", "Bob", ThirdReplay)
            ));
            await ScoutTwiceAsync();
            var scouted = Scouted();
            scouted["Version"] = $"{ScoutedTournaments.TeamsVersion}+an older scouter";
            File.WriteAllText(Out(ScoutedTournaments.FileName), scouted.ToString());
            _options.CatchUpRequests = 1;

            // Each run scouts the newest tournaments again until it has sent the requests it may, and takes over the others.
            Assert.That(await RunWithoutTheReplaysAsync(), Is.EqualTo(new[] { ThirdReplay + ".json" }));
            Assert.That(Scouters(), Is.EquivalentTo(new Dictionary<string, string?>()
            {
                ["3700001"] = "an older scouter",
                ["3700002"] = "an older scouter",
                ["3700003"] = null,
            }));
            Assert.That(JObject.Parse(File.ReadAllText(Out("output.json"))).Properties().Select(p => p.Value["Teams"]!.Count()), Is.EqualTo(new[] { 0, 2, 2 }), "taken over or scouted, all teams are there");
            Assert.That(await RunWithoutTheReplaysAsync(), Is.EqualTo(new[] { OtherGoneReplay + ".json" }));
            // A tournament is scouted whole, also when it needs more requests than are left.
            Assert.That(await RunWithoutTheReplaysAsync(), Is.EquivalentTo(new[] { Replay + ".json", GoneReplay + ".json" }));

            Assert.That(await RunWithoutTheReplaysAsync(), Is.Empty);
            Assert.That(Scouters().Values, Is.All.Null);
            Assert.That((string?)Scouted()["Version"], Is.EqualTo(ScoutedTournaments.CurrentVersion));
        }

        [Test]
        public async Task WithoutCatchUpTheTeamsOfAnOlderScouterStay()
        {
            await ScoutTwiceAsync();
            var scouted = Scouted();
            scouted["Version"] = $"{ScoutedTournaments.TeamsVersion}+an older scouter";
            File.WriteAllText(Out(ScoutedTournaments.FileName), scouted.ToString());

            Assert.That(await RunWithoutTheReplaysAsync(), Is.Empty);
            Assert.That(await RunWithoutTheReplaysAsync(), Is.Empty);
            Assert.That(Scouters().Values, Is.All.EqualTo("an older scouter"));
        }

        [Test]
        public async Task TeamsOfAnotherVersionAreNotTakenOver()
        {
            await ScoutTwiceAsync();
            var scouted = Scouted();
            scouted["Version"] = "0+an older scouter";
            File.WriteAllText(Out(ScoutedTournaments.FileName), scouted.ToString());

            Assert.That(await RunWithoutTheReplaysAsync(), Has.Length.EqualTo(3));
        }

        [Test]
        public async Task AStoppedRunKeepsWhatTheLastRunTakesOver()
        {
            await ScoutTwiceAsync();
            var scouted = File.ReadAllText(Out(ScoutedTournaments.FileName));
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.Users(
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "chansey and lulu", Replay, GoneReplay, Replay + "2"),
                ParserOutput.Match("3700002", "Another Cup - Finals", "Alice", "Bob", OtherGoneReplay)
            ));
            _options.MaxRequests = 1;

            Assert.That(await RunWithoutTheReplaysAsync(ExitCodes.RequestLimit), Is.EqualTo(new[] { Replay + ".json" }));

            Assert.That(File.ReadAllText(Out(ScoutedTournaments.FileName)), Is.EqualTo(scouted));
        }

        [Test]
        public async Task TheRequestLimitStopsTheRunAndTheNextOneContinues()
        {
            WritePreviousOutputs();
            _options.MaxRequests = 1;

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.RequestLimit));
            AssertPreviousOutputsUntouched();
            // Tournaments are scouted by name: "Another Cup" first.
            Assert.That(_server.Requests, Is.EqualTo(new[] { OtherGoneReplay + ".json" }));

            _options.MaxRequests = 0;
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            // The replay found gone in the first run is not requested again; the old output's tournaments are gone.
            Assert.That(_server.Requests, Has.Count.EqualTo(3));
            Assert.That(JObject.Parse(File.ReadAllText(Out("output.json")))["3700001"]!["Teams"], Has.Count.EqualTo(2));
            Assert.That(File.Exists(Out("Tournaments/3600000.json")), Is.False);
        }

        [Test]
        public async Task ATournamentLargerThanTheRequestLimitIsDoneOverSeveralRuns()
        {
            var fixture = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json"));
            var replays = Enumerable.Range(1, Collector.ReplaysPerScoutingCall * 2 + 5).Select(i => $"{Replay}{i}").ToArray();
            foreach (var replay in replays)
            {
                _server.Serve(replay + ".json", fixture);
            }
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.Users(ParserOutput.Match("3700001", "Test Open - Replays", "Alice", "Bob", replays)));
            _options.MaxRequests = Collector.ReplaysPerScoutingCall + 5;

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.RequestLimit));
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            // Each run keeps the chunks it completed: the second run requests only the stopped chunk again and the rest.
            Assert.That(_server.Requests, Has.Count.EqualTo(replays.Length + 5));
            // All replays show the same two teams: merged over the whole tournament, not per chunk.
            var teams = (JArray)JObject.Parse(File.ReadAllText(Out("output.json")))["3700001"]!["Teams"]!;
            Assert.That(teams, Has.Count.EqualTo(2));
            Assert.That(teams.Select(team => team["Replays"]!.Count()), Is.All.EqualTo(replays.Length));
        }

        [Test]
        public async Task ARefusingServerStopsTheRun()
        {
            WritePreviousOutputs();
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.Users(
                ParserOutput.Match("3700001", "Test Open - Round 1", "Alice", "Bob", Replay, GoneReplay, OtherGoneReplay, Replay + "2")
            ));
            foreach (var replay in new[] { Replay, GoneReplay, OtherGoneReplay, Replay + "2" })
            {
                _server.Answer(replay + ".json", HttpStatusCode.Forbidden);
            }

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Stopped));

            AssertPreviousOutputsUntouched();
            Assert.That(_server.Requests, Has.Count.EqualTo(ReplayRequestGuard.RefusalsToStop));
        }

        [Test]
        public async Task MatchesWithoutTournamentsLeaveTheOutputsAlone()
        {
            WritePreviousOutputs();
            File.WriteAllText(_options.MatchesPath!, "{}");

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Error));

            AssertPreviousOutputsUntouched();
            Assert.That(_server.Requests, Is.Empty);
        }

        [Test]
        public async Task AMissingMatchesFileWithoutFallbackIsAnError()
        {
            WritePreviousOutputs();
            File.Delete(_options.MatchesPath!);

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Error));

            AssertPreviousOutputsUntouched();
        }

        [Test]
        public async Task DoesNotWriteOverTheMatchesItReads()
        {
            _options.OutputDirectory = _dir.File("parser");

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Usage));

            Assert.That(_server.Requests, Is.Empty);
        }
    }
}
