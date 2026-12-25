using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace TournamentTeamCollector.Tests
{
    /// <summary>Whole runs that write Matches/, against a replay server in memory; checks the files against the contract.</summary>
    public class MatchFilesRunTests
    {
        private const string Replay = "https://replay.pokemonshowdown.com/smogtours-gen9ou-848010";
        // The same battle as a Gen 8 replay an hour later: one Match across two Formats.
        private const string Gen8Replay = "https://replay.pokemonshowdown.com/smogtours-gen8ou-848011";
        private const string GoneReplay = "https://replay.pokemonshowdown.com/gen8ou-1369777628";
        private const string OtherGoneReplay = "https://replay.pokemonshowdown.com/gen8challengecup1v1-1686010368";
        private const int UploadTime = 1749304382;

        private TempDirectory _dir = null!;
        private FakeReplayServer _server = null!;
        private RunOptions _options = null!;

        private string Out(string path) => Path.Combine(_options.OutputDirectory, path);

        private JObject Read(string path) => JsonFile.Read(Out(Path.Combine(MatchFiles.Folder, path)));

        private static MovedClock ClockAt(DateTimeOffset time) => new(time - DateTimeOffset.UtcNow);

        private static int Day(int year, int month, int day) => (int)(new DateTime(year, month, day) - DateTime.UnixEpoch).TotalDays;

        [SetUp]
        public void SetUp()
        {
            _dir = new TempDirectory();
            Directory.CreateDirectory(_dir.File("parser"));
            Directory.CreateDirectory(_dir.File("out"));
            var fixture = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json"));
            var gen8 = JObject.Parse(fixture);
            gen8["id"] = "smogtours-gen8ou-848011";
            gen8["formatid"] = "gen8ou";
            gen8["format"] = "[Gen 8] OU";
            gen8["uploadtime"] = UploadTime + 3600;
            gen8["log"] = ((string)gen8["log"]!).Replace("|tier|[Gen 9] OU", "|tier|[Gen 8] OU");
            _server = new FakeReplayServer().Serve(Replay + ".json", fixture).Serve(Gen8Replay + ".json", gen8.ToString());

            File.WriteAllText(_dir.File("categories.json"), """
                {
                  "categories": ["Official", "Unofficial", "Other"],
                  "fallback": "Other",
                  "forums": [
                    { "category": "Official", "forums": ["tournaments.34"] },
                    { "category": "Unofficial", "forums": ["unofficial-tournaments.666"] }
                  ]
                }
                """);
            File.WriteAllText(_dir.File("parser/forums.json"), """
                {
                  "forums": {
                    "tournaments.34": { "u": "https://www.smogon.com/forums/forums/tournaments.34/", "p": null, "n": "Tournaments" },
                    "unofficial-tournaments.666": { "u": "https://www.smogon.com/forums/forums/unofficial-tournaments.666/", "p": "tournaments.34", "n": null }
                  },
                  "threads": { "3700001": "unofficial-tournaments.666", "3700002": "unofficial-tournaments.666", "3700003": "unofficial-tournaments.666" }
                }
                """);
            _options = new RunOptions()
            {
                MatchesPath = _dir.File("parser/output.json"),
                ReplayDatabasePath = _dir.File("ShowdownReplayScouter.db"),
                OutputDirectory = _dir.File("out"),
                RequestDelay = TimeSpan.Zero,
                MaxConcurrentReplayAnalysis = 1,
                MatchFiles = true,
                ForumsPath = _dir.File("parser/forums.json"),
                CategoriesPath = _dir.File("categories.json"),
                // Half a year after the replays: players.json leaves out Alts not used for three years.
                Clock = ClockAt(new DateTimeOffset(2025, 12, 1, 0, 0, 0, TimeSpan.Zero)),
            };
            ParserOutput.Write(_options.MatchesPath, ParserOutput.SmogonUsers(
                new Dictionary<string, string>() { ["pitfire"] = "Pitfire", ["cl main"] = "CL Main" },
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "cl main", Replay, Gen8Replay, GoneReplay).Posted(2025, 6, 7).WonBy("cl main"),
                ParserOutput.Match("3700002", "Test Open - Finals", "pitfire", "alice").Posted(2025, 6, 14),
                // Scouted before the round thread (by name): its link is a Game of the round thread's Match.
                ParserOutput.Match("3700003", "Test Open - Replays", "pitfire", "cl main", Replay).Posted(2025, 6, 20),
                ParserOutput.Match("3700004", "Another Cup - Finals", "alice", "bob", OtherGoneReplay).Posted(2024, 1, 5).WonBy(null)
            ));
        }

        [TearDown]
        public void TearDown() => _dir.Dispose();

        [Test]
        public async Task WritesTheMatchFilesNextToTheOutputs()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            Assert.That(Directory.GetFileSystemEntries(_options.OutputDirectory).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "output.json", "outputJustThreads.json", "newOutput.json", "Tournaments", "Matches", ScoutedTournaments.FileName, GameDetailsFile.Folder }));
            Assert.That(Directory.GetFileSystemEntries(Out("Matches"), "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(Out("Matches"), path).Replace('\\', '/')),
                Is.EquivalentTo(new[]
                {
                    "index.json", "tournaments.json", "players.json", "Formats", "Formats/gen9ou.json", "Formats/gen8ou.json",
                    "Tournaments", "Tournaments/test-open.json", "Tournaments/another-cup.json",
                    "Players", "Players/pitfire.json", "Players/cl~20main.json",
                }));
            foreach (var file in Directory.GetFiles(Out("Matches"), "*.json", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);
                Assert.That((int?)JsonFile.Read(file)["v"], Is.EqualTo(1), file);
                Assert.That(text, Does.Not.Contain("\n"), "without indentation");
            }

            // index.json: the Formats with Games, most Games first.
            var index = Read("index.json");
            Assert.That((string?)index["generated"], Does.Match(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$"));
            Assert.That(index["formats"]!.Select(f => ((string?)f["id"], (string?)f["name"], (int)f["games"]!, (int)f["matches"]!, (int)f["lastDay"]!)),
                Is.EqualTo(new[] { ("gen8ou", "[Gen 8] OU", 1, 1, UploadTime / 86400), ("gen9ou", "[Gen 9] OU", 1, 1, UploadTime / 86400) }));

            // tournaments.json: every Tournament, newest first, its threads oldest first.
            var tournaments = Read("tournaments.json");
            Assert.That(tournaments["categories"]!.Values<string>(), Is.EqualTo(new[] { "Official", "Unofficial", "Other" }));
            var formats = tournaments["formats"]!.Values<string>().ToList();
            Assert.That(formats, Is.EqualTo(new[] { "gen8ou", "gen9ou" }));
            var (open, cup) = (tournaments["tournaments"]![0]!, tournaments["tournaments"]![1]!);
            Assert.That(((string?)open["id"], (string?)open["name"], (int)open["category"]!, (int?)open["year"], (string?)open["forum"], (int)open["games"]!),
                Is.EqualTo(("test-open", "Test Open", 1, (int?)2025, "unofficial-tournaments.666", 2)), "the nearest forum with a rule");
            Assert.That(open["formats"]!.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("[[0,1],[1,1]]"));
            Assert.That(open["threads"]!.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo(
                $"[[3700001,\"Round 1\",{Day(2025, 6, 7)},1,1],[3700002,\"Finals\",{Day(2025, 6, 14)},1,0],[3700003,\"Replays\",{Day(2025, 6, 20)},1,0]]"));
            Assert.That(((string?)cup["id"], (int)cup["category"]!, (string?)cup["forum"], (int)cup["games"]!),
                Is.EqualTo(("another-cup", 2, (string?)null, 0)), "listed without Games; the forum file does not know its thread");
            Assert.That(cup["threads"]!.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo($"[[3700004,\"Finals\",{Day(2024, 1, 5)},1,0]]"));

            // players.json: the Players with Games, with their Alts.
            var players = Read("players.json");
            Assert.That(players["formats"]!.Values<string>(), Is.EqualTo(formats));
            Assert.That(players["players"]!.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo(
                "[[\"cl main\",\"CL Main\",[\"chansey and lulu\"],[[0,1],[1,1]]],[\"pitfire\",\"Pitfire\",[\"pitfire\"],[[0,1],[1,1]]]]"));

            // A Format file holds the Match with both its Games, the other Format's too.
            foreach (var format in formats)
            {
                var file = Read($"Formats/{format}.json");
                Assert.That((string?)file["formats"]![0], Is.EqualTo(format));
                AssertMatchOfRoundOne(file);
            }
            // A Player's file holds the Match too, with the same tables.
            AssertMatchOfRoundOne(Read("Players/pitfire.json"));
            AssertMatchOfRoundOne(Read("Players/cl~20main.json"));
            var openFile = Read("Tournaments/test-open.json");
            AssertMatchOfRoundOne(openFile);
            Assert.That((string?)openFile["formats"]![0], Is.EqualTo("gen9ou"), "in the order the file uses them");
            var cupFile = Read("Tournaments/another-cup.json");
            foreach (var table in new[] { "players", "species", "teams", "games", "matches" })
            {
                Assert.That(cupFile[table], Is.Empty, table);
            }
        }

        private void AssertMatchOfRoundOne(JObject file)
        {
            var formats = file["formats"]!.Values<string>().ToList();
            Assert.That(file["players"]!.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("[[\"pitfire\",\"Pitfire\"],[\"cl main\",\"CL Main\"]]"));
            var match = file["matches"]!.Single();
            Assert.That(match.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo($"[3700001,0,1,2,{Day(2025, 6, 7)},[0,1]]"), "CL Main won");

            var games = (JArray)file["games"]!;
            Assert.That(games.Select(game => (string?)game[0]), Is.EqualTo(new[] { "smogtours-gen9ou-848010", "smogtours-gen8ou-848011" }), "in the order they were played");
            Assert.That(games.Select(game => formats[(int)game[1]!]), Is.EqualTo(new[] { "gen9ou", "gen8ou" }));
            var teams = (JArray)file["teams"]!;
            foreach (var game in games)
            {
                Assert.That(game, Has.Count.EqualTo(12));
                Assert.That(((int)game[2]! - UploadTime) % 3600, Is.Zero);
                Assert.That(((string?)game[3], (string?)game[4], (int)game[5]!), Is.EqualTo(("pitfire", "chansey and lulu", 2)), "the replay's winner");
                Assert.That((int)game[8]!, Is.EqualTo(1), "Pitfire, Player a, played side 1 as pitfire");
                Assert.That(((int)game[9]!, (int)game[10]!), Is.EqualTo((488, 0)));
                Assert.That(new[] { (int)game[6]!, (int)game[7]! }, Has.All.InRange(0, teams.Count - 1));
                Assert.That((int)game[6]!, Is.Not.EqualTo((int)game[7]!));
            }

            var species = file["species"]!.Values<string>().ToList();
            var moves = file["moves"]!.Values<string>().ToList();
            foreach (var game in games)
            {
                AssertDetailsOfTheFixture(file, (JArray)game[11]!);
            }
            Assert.That(games.SelectMany(game => new[] { (int)game[6]!, (int)game[7]! }).Distinct().Count(), Is.EqualTo(teams.Count), "only the Teams of its Games");
            foreach (var team in teams)
            {
                Assert.That(team, Has.Count.InRange(1, 6));
                foreach (var mon in team)
                {
                    Assert.That(mon, Has.Count.InRange(6, 7));
                    Assert.That((int)mon[5]!, Is.AnyOf(0, 1));
                    Assert.That((int)mon[0]!, Is.InRange(0, species.Count - 1));
                    Assert.That(mon[4]!.Select(move => (int)move), Has.All.InRange(0, moves.Count - 1));
                    foreach (var (table, position) in new[] { ("items", 1), ("abilities", 2), ("teras", 3) })
                    {
                        Assert.That((int)mon[position]!, Is.InRange(-1, file[table]!.Count() - 1));
                    }
                }
            }

            // The Teams are those of output.json, with their Sets.
            string? Name(string table, JToken index) => (int)index! is var i and >= 0 ? (string?)file[table]![i] : null;
            var written = teams.Select(team => string.Join(" / ", team.Select(mon => Describe(
                Name("species", mon[0]!)!, Name("items", mon[1]!), Name("abilities", mon[2]!), Name("teras", mon[3]!),
                mon[4]!.Select(move => Name("moves", move)!), (int)mon[5]! == 1, mon.Count() > 6 ? mon[6]!.Select(other => Name("species", other)!) : []))));
            Assert.That(written.ToHashSet(), Is.EquivalentTo(TeamsOfOutput("3700001")));
            Assert.That(string.Join(" ", written), Does.Contain("Deoxys-Speed|").And.Contain("Weezing-Galar|").And.Contain("|Deoxys"), "with the other names of a form");
        }

        /// <summary>The details of the fixture's Game: pitfire forfeited on turn 21, with one Pokémon left.</summary>
        private static void AssertDetailsOfTheFixture(JObject file, JArray details)
        {
            var species = file["species"]!.Values<string>().ToList();
            var teras = file["teras"]!.Values<string>().ToList();
            List<string?> Names(JToken names) => names.Select(name => species[(int)name]).ToList();
            List<(string?, int)> Faints(JToken faints) => faints.Select(faint => (species[(int)faint[0]!], (int)faint[1]!)).ToList();

            Assert.That(((int)details[0]!, GameDetailsCodec.Ends[(int)details[1]!], (int)details[2]!), Is.EqualTo((21, "forfeit", 1)), "turns, end, team preview");
            Assert.That(details, Has.Count.EqualTo(5));
            var (side1, side2) = (details[3]!, details[4]!);
            Assert.That(Names(side1[0]!), Is.EqualTo(new[] { "Deoxys-Speed" }));
            Assert.That(Names(side2[0]!), Is.EqualTo(new[] { "Gholdengo" }));
            Assert.That(Names(side1[1]!), Is.EquivalentTo(new[] { "Deoxys-Speed", "Iron Moth", "Great Tusk", "Gholdengo", "Walking Wake", "Raging Bolt" }));
            Assert.That(Names(side2[1]!), Is.EquivalentTo(new[] { "Gholdengo", "Alomomola", "Dragonite", "Great Tusk", "Weezing-Galar", "Latios" }));
            Assert.That(Faints(side1[2]!), Is.EqualTo(new[] { ("Deoxys-Speed", 1), ("Iron Moth", 5), ("Gholdengo", 9), ("Walking Wake", 16), ("Raging Bolt", 19) }));
            Assert.That(Faints(side2[2]!), Is.EqualTo(new[] { ("Weezing-Galar", 11), ("Latios", 18) }));
            Assert.That(side1, Has.Count.EqualTo(3), "no Terastallization");
            Assert.That((species[(int)side2[3]![0]!], teras[(int)side2[3]![1]!], (int)side2[3]![2]!), Is.EqualTo(("Latios", "Steel", 12)));
        }

        [Test]
        public async Task GamesOfAnOlderScouterHaveNoDetailsUntilTheCatchUpReadsThem()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            // The outputs as an older scouter left them: teams without Game details.
            var scouted = JsonFile.Read(Out(ScoutedTournaments.FileName));
            scouted["Version"] = $"{ScoutedTournaments.TeamsVersion}+an older scouter";
            File.WriteAllText(Out(ScoutedTournaments.FileName), scouted.ToString());
            Directory.Delete(Out(GameDetailsFile.Folder), true);
            TestFiles.ForgetReplays(_options);
            var requests = _server.Requests.Count;

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            Assert.That(_server.Requests, Has.Count.EqualTo(requests));
            Assert.That(Read("Formats/gen9ou.json")["games"]!.Select(game => game.Count()), Is.All.EqualTo(11), "details not read yet");

            _options.CatchUpRequests = 10;
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            var file = Read("Formats/gen9ou.json");
            Assert.That(file["games"]!.Select(game => game.Count()), Is.All.EqualTo(12));
            AssertDetailsOfTheFixture(file, (JArray)file["games"]![0]![11]!);
        }

        /// <summary>The Teams of a thread as output.json has them, in the words of <see cref="Describe"/>.</summary>
        private HashSet<string> TeamsOfOutput(string threadId) => JsonFile.Read(Out("output.json"))[threadId]!["Teams"]!
            .Select(team => string.Join(" / ", team["Pokemon"]!.Select(mon => Describe(
                (string)mon["Name"]!, (string?)mon["Item"], (string?)mon["Ability"], (string?)mon["TeraType"], mon["Moves"]!.Values<string>()!, (bool)mon["Lead"]!,
                mon["AltNames"]!.Values<string>().Append((string?)mon["FormName"]).OfType<string>().Select(name => name.Split(", ")[0])
                    .Where(name => name != (string)mon["Name"]! && name.Split('-')[0] == ((string)mon["Name"]!).Split('-')[0]).Distinct()!))))
            .ToHashSet();

        private static string Describe(string species, string? item, string? ability, string? tera, IEnumerable<string> moves, bool lead, IEnumerable<string> others) =>
            $"{species}|{item}|{ability}|{tera}|{string.Join(",", moves)}|{lead}|{string.Join(",", others)}";

        /// <summary>Every file of the outputs by path, with the time Matches/index.json was made left out.</summary>
        private Dictionary<string, string> Outputs() =>
            Directory.GetFiles(_options.OutputDirectory, "*", SearchOption.AllDirectories).ToDictionary(
                path => Path.GetRelativePath(_options.OutputDirectory, path).Replace('\\', '/'),
                path => System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), "\"generated\":\"[^\"]*\"", "\"generated\":\"\""));

        [Test]
        public async Task TakingOverTheTournamentsThatDidNotChangeWritesTheSameOutputs()
        {
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            // The first run asked the server for every replay; this one answers them all from the cache.
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            var scouted = Outputs();
            var requests = _server.Requests.Count;
            // Without the analysed replays, a tournament that is scouted again asks the server.
            TestFiles.ForgetReplays(_options);

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            Assert.That(_server.Requests, Has.Count.EqualTo(requests), "every tournament taken over");
            var takenOver = Outputs();
            Assert.That(takenOver.Keys, Is.EquivalentTo(scouted.Keys));
            Assert.That(takenOver.Keys, Does.Contain("Tournaments/3700001.json").And.Contain("Matches/Formats/gen9ou.json").And.Contain(ScoutedTournaments.FileName));
            foreach (var (path, text) in scouted)
            {
                Assert.That(takenOver[path], Is.EqualTo(text), path);
            }
        }

        [Test]
        public async Task TheTimeOfTheRunDecidesWhichAltsAreTooOldForPlayersJson()
        {
            _options.Clock = ClockAt(new DateTimeOffset(2028, 12, 1, 0, 0, 0, TimeSpan.Zero));

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            Assert.That((string?)Read("index.json")["generated"], Does.StartWith("2028-12-01T"));
            Assert.That(Read("players.json")["players"]!.Select(player => ((string?)player[0], string.Join(",", player[2]!))),
                Is.EqualTo(new[] { ("cl main", ""), ("pitfire", "pitfire") }), "chansey and lulu was last used in June 2025");
        }

        [Test]
        public async Task AStoppedRunLeavesThePreviousMatchFiles()
        {
            Directory.CreateDirectory(Out("Matches"));
            File.WriteAllText(Out("Matches/index.json"), "previous");
            _options.MaxRequests = 1;

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.RequestLimit));

            Assert.That(File.ReadAllText(Out("Matches/index.json")), Is.EqualTo("previous"));
            Assert.That(Directory.GetFileSystemEntries(_options.OutputDirectory).Select(Path.GetFileName), Is.EquivalentTo(new[] { "Matches" }));

            _options.MaxRequests = 0;
            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            Assert.That((int?)Read("index.json")["v"], Is.EqualTo(1));
            Assert.That(Directory.GetFileSystemEntries(_options.OutputDirectory).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "output.json", "outputJustThreads.json", "newOutput.json", "Tournaments", "Matches", ScoutedTournaments.FileName, GameDetailsFile.Folder }));
        }

        [TestCase(null)]
        [TestCase("missing.json")]
        public async Task WithoutForumFileTheCategoriesComeFromTheNames(string? forums)
        {
            _options.ForumsPath = forums == null ? null : _dir.File(forums);
            var console = Console.Out;
            using var output = new StringWriter();
            Console.SetOut(output);
            try
            {
                Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));
            }
            finally
            {
                Console.SetOut(console);
            }

            Assert.That(output.ToString().Split('\n').Count(line => line.Contains("the Categories of the Tournaments come from their names")), Is.EqualTo(1));
            var tournaments = Read("tournaments.json")["tournaments"]!;
            Assert.That(tournaments.Select(t => ((int)t["category"]!, (string?)t["forum"])), Is.All.EqualTo((2, (string?)null)));
        }

        [Test]
        public async Task MarksTheLeadsOfAGameWithoutTeamPreview()
        {
            // The scouter knows who led only when the replay shows no team preview (Gen 1 to 4).
            const string gen3Replay = "https://replay.pokemonshowdown.com/smogtours-gen3ou-848012";
            var gen3 = JObject.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json")));
            gen3["id"] = "smogtours-gen3ou-848012";
            gen3["formatid"] = "gen3ou";
            gen3["format"] = "[Gen 3] OU";
            gen3["log"] = string.Join('\n', ((string)gen3["log"]!).Split('\n')
                .Where(line => line != "|clearpoke" && line != "|teampreview" && !line.StartsWith("|poke|") && !line.StartsWith("|teamsize|"))
                .Select(line => line == "|gen|9" ? "|gen|3" : line == "|tier|[Gen 9] OU" ? "|tier|[Gen 3] OU" : line));
            _server.Serve(gen3Replay + ".json", gen3.ToString());
            ParserOutput.Write(_options.MatchesPath!, ParserOutput.SmogonUsers(
                new Dictionary<string, string>() { ["pitfire"] = "Pitfire", ["cl main"] = "CL Main" },
                ParserOutput.Match("3700001", "Test Open - Round 1", "pitfire", "cl main", Replay).Posted(2025, 6, 7),
                ParserOutput.Match("3700002", "Test Open - Finals", "pitfire", "cl main", gen3Replay).Posted(2025, 6, 14)
            ));

            Assert.That(await Collector.RunAsync(_options, _server), Is.EqualTo(ExitCodes.Done));

            List<string> Leads(string format)
            {
                var file = Read($"Formats/{format}.json");
                var species = file["species"]!.Values<string>().ToList();
                return file["teams"]!.SelectMany(team => team).Where(pokemon => (int)pokemon[5]! == 1).Select(pokemon => species[(int)pokemon[0]!]!).ToList();
            }
            Assert.That(Leads("gen3ou"), Is.EquivalentTo(new[] { "Deoxys-Speed", "Gholdengo" }), "the first Pokémon of each side");
            Assert.That(Leads("gen9ou"), Is.Empty, "with team preview the scouter marks none");
        }
    }
}
