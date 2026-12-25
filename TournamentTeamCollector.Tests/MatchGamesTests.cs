using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ShowdownReplayScouter.Core.Data;

namespace TournamentTeamCollector.Tests
{
    /// <summary>Games, Alts and the match files, from scouting results as the scouter returns them.</summary>
    public class MatchGamesTests
    {
        private const string Server = "https://replay.pokemonshowdown.com/";

        /// <summary>The replay as the scouter returns it in the Team of one side.</summary>
        private static Replay Replay(string id, string side, string alt1, string alt2, int uploadTime, string? winner = null) => new()
        {
            Id = id,
            Link = new Uri(Server + id),
            FormatId = ReplayLinks.FormatOf(id)!,
            Format = ReplayLinks.FormatOf(id) == "gen8ou" ? "[Gen 8] OU" : "[Gen 9] OU",
            P1 = alt1,
            P2 = alt2,
            Players = [alt1, alt2],
            UploadTime = uploadTime,
            Views = 12,
            Winner = winner!,
            PlayerInfo = new PlayerInfo() { PlayerValue = side, PlayerName = side == "p1" ? alt1 : alt2 },
        };

        private static Team Team(string lead, params Replay[] replays) => new()
        {
            Pokemon =
            [
                new Pokemon() { Name = lead, Lead = true, Item = "Leftovers", Ability = "Pressure", TeraType = "Fairy", Moves = ["Protect", "Toxic"] },
                new Pokemon() { Name = "Urshifu-Rapid-Strike", FormName = "Urshifu", Moves = ["Surging Strikes"] },
            ],
            Replays = [.. replays],
        };

        /// <summary>The Teams of both sides of each replay: (id, alt of side 1, alt of side 2, upload time, winner).</summary>
        private static List<Team> Teams(params (string Id, string Alt1, string Alt2, int UploadTime, string? Winner)[] replays) =>
            replays.SelectMany(replay => new[]
            {
                Team("Kingambit", Replay(replay.Id, "p1", replay.Alt1, replay.Alt2, replay.UploadTime, replay.Winner)),
                Team("Great Tusk", Replay(replay.Id, "p2", replay.Alt1, replay.Alt2, replay.UploadTime, replay.Winner)),
            }).ToList();

        private static int MatchOf(MatchTable table, string threadId, string first)
        {
            table.TryGetThread(threadId, out var thread);
            return Enumerable.Range(0, table.Matches.Count)
                .Single(match => table.Matches[match].Thread == thread && table.PlayerKeys[table.Matches[match].A] == first);
        }

        [Test]
        public void AReplayInARoundThreadAndInAReplayCollectionIsAGameOfTheRoundThread()
        {
            var table = ParserOutput.Table(
                ParserOutput.Match("10", "SPL XVI - Replays", "mada", "setsu", Server + "gen9ou-101?p2").Posted(2025, 2, 1),
                ParserOutput.Match("11", "SPL XVI - Week 1", "mada", "setsu", Server + "gen9ou-101").Posted(2025, 1, 25)
            );
            var games = new ScoutedGames(table);

            // The collection is scouted first: the Game waits for its round thread.
            games.AddThread("10", Teams(("gen9ou-101", "Mada", "setsu", 1000, "Mada")));
            Assert.That(games.Games, Is.Empty);
            games.AddThread("11", Teams(("gen9ou-101", "Mada", "setsu", 1000, "Mada")));

            var game = games.Games.Single();
            Assert.That(game.Match, Is.EqualTo(MatchOf(table, "11", "mada")));
            Assert.That((game.Winner, game.Team1, game.Team2), Is.EqualTo(((byte)1, 0, 1)));
            Assert.That(games.Formats[game.Format], Is.EqualTo("gen9ou"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AGameWaitingForARoundThreadThatLacksItStaysWithTheCollection(bool roundThreadScouted)
        {
            var table = ParserOutput.Table(
                ParserOutput.Match("10", "SPL XVI - Replays", "mada", "setsu", Server + "gen9ou-101").Posted(2025, 2, 1),
                ParserOutput.Match("11", "SPL XVI - Week 1", "mada", "setsu", Server + "gen9ou-101?p2").Posted(2025, 1, 25)
            );
            var games = new ScoutedGames(table);

            games.AddThread("10", Teams(("gen9ou-101", "Mada", "setsu", 1000, "Mada")));
            if (roundThreadScouted)
            {
                // Its link there named a page the server does not have.
                games.AddThread("11", []);
            }
            games.Complete();

            var game = games.Games.Single();
            Assert.That(game.Match, Is.EqualTo(MatchOf(table, "10", "mada")));
            Assert.That((game.Team1, game.Team2, games.Teams.Count), Is.EqualTo((0, 1, 2)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AReplayInAnArchiveWhoseFirstPostIsEditedIsAGameOfTheTournamentsOwnCollection(bool archiveFirst)
        {
            // "SV OU Official Tournament Replays" adds the replays of every official OU tournament to its first post of
            // 2023, so the parser dates them 2023; the battle was in 2026.
            var table = ParserOutput.Table(
                ParserOutput.Match("30", "SV OU Official Tournament Replays", "sirpeanutcronch", "soulwind", Server + "gen9ou-968633").Posted(2023, 3, 25),
                ParserOutput.Match("31", "SCL VI - Replays", "sirpeanutcronch", "soulwind", Server + "gen9ou-968633").Posted(2026, 8, 30)
            );
            var games = new ScoutedGames(table);
            var played = (int)new DateTimeOffset(2026, 8, 30, 20, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var teams = Teams(("gen9ou-968633", "sirpeanutcronch", "SOULWIND", played, "sirpeanutcronch"));

            foreach (var thread in archiveFirst ? new[] { "30", "31" } : ["31", "30"])
            {
                games.AddThread(thread, teams);
            }
            games.Complete();

            Assert.That(games.Games.Single().Match, Is.EqualTo(MatchOf(table, "31", "sirpeanutcronch")));
        }

        [Test]
        public void AReplayLinkedByTwoMatchesIsAGameOfTheMatchWhosePlayersPlayedIt()
        {
            var table = ParserOutput.Table(
                ParserOutput.Match("20", "SPL XVI - Week 2", "alpha", "beta", Server + "gen9ou-201").Posted(2025, 2, 1),
                ParserOutput.Match("20", "SPL XVI - Week 2", "gamma", "delta", Server + "gen9ou-201", Server + "gen9ou-202").Posted(2025, 2, 2)
            );
            var games = new ScoutedGames(table);

            games.AddThread("20", Teams(("gen9ou-201", "Gamma", "delta", 1000, null), ("gen9ou-202", "Gamma", "delta", 2000, null)));

            Assert.That(games.Games.Select(game => game.Match), Is.All.EqualTo(MatchOf(table, "20", "gamma")));
            Assert.That(games.Games, Has.Count.EqualTo(2));
        }

        /// <summary>
        /// A manager posts the replay of a player of the team: the parser makes it a match of the manager, against the first
        /// user the post names ("over", from "THIS ISN'T OVER YET"). The thread pairs the replay's players, without a link.
        /// </summary>
        [Test]
        public void AGameWhoseMatchItsPlayersAreNotInIsAGameOfThePairingOfTheThreadThatTheyAre()
        {
            var table = ParserOutput.Table(
                ParserOutput.Match("40", "SCL VI - Week 3", "mada", "setsu").Posted(2026, 9, 1).WonBy("setsu"),
                ParserOutput.Match("40", "SCL VI - Week 3", "finchinator", "soulwind").Posted(2026, 9, 1),
                ParserOutput.Match("40", "SCL VI - Week 3", "finchinator", "over", Server + "gen9ou-401").Posted(2026, 9, 4).WonBy(null)
            );
            var games = new ScoutedGames(table);

            games.AddThread("40", Teams(("gen9ou-401", "Mada", "setsu", 1000, "setsu")));

            var match = table.Matches[games.Games.Single().Match];
            Assert.That((table.PlayerKeys[match.A], table.PlayerKeys[match.B]), Is.EqualTo(("mada", "setsu")));
            Assert.That((match.Winner, match.Day), Is.EqualTo(((byte)2, MatchTable.Day(new DateTime(2026, 9, 1)))));
        }

        [Test]
        public void AGameWhosePlayersTheThreadDoesNotPairStaysWithItsMatch()
        {
            var table = ParserOutput.Table(
                ParserOutput.Match("40", "SCL VI - Week 3", "mada", "setsu").Posted(2026, 9, 1),
                ParserOutput.Match("41", "SCL VI - Week 4", "mada", "kor").Posted(2026, 9, 8),
                ParserOutput.Match("40", "SCL VI - Week 3", "finchinator", "over", Server + "gen9ou-401").Posted(2026, 9, 4).WonBy(null)
            );
            var games = new ScoutedGames(table);

            // Mada played Kor, whom another thread pairs with Mada.
            games.AddThread("40", Teams(("gen9ou-401", "Mada", "Kor", 1000, "Kor")));

            Assert.That(games.Games.Single().Match, Is.EqualTo(MatchOf(table, "40", "finchinator")));
        }

        [Test]
        public void AnAltIsThePlayerItPlaysForAcrossTheGames()
        {
            var table = ParserOutput.Table(
                ParserOutput.Match("1", "SPL XVI - Week 1", "mada", "setsu", Server + "gen9ou-101").Posted(2025, 1, 1),
                ParserOutput.Match("2", "SPL XVI - Week 2", "mada", "kor", Server + "gen9ou-102").Posted(2025, 1, 8),
                ParserOutput.Match("2", "SPL XVI - Week 2", "alpha", "beta", Server + "gen9ou-103").Posted(2025, 1, 8),
                ParserOutput.Match("3", "SPL XVI - Week 3", "setsu", "mada", Server + "gen9ou-104").Posted(2025, 1, 15)
            );
            var games = new ScoutedGames(table);
            games.AddThread("1", Teams(("gen9ou-101", "Mada", "setsu123", 1000, "Mada")));
            games.AddThread("2", Teams(("gen9ou-102", "mada (smog)", "Kor", 2000, "Kor"), ("gen9ou-103", "x1", "x2", 2100, "x2")));
            games.AddThread("3", Teams(("gen9ou-104", "Mada", "setsu123", 3000, "setsu123")));

            var alts = AltPlayers.Assign(games, new Overrides());

            string? PlayerOf(string alt) => alts.PlayerOf(games.Alts.Find(alt)) is var player and >= 0 ? table.PlayerKeys[player] : null;
            // Its own name, the other side of a Game whose other Alt is a user's name, and a name voted for over the Games.
            Assert.That(PlayerOf("Mada"), Is.EqualTo("mada"));
            Assert.That(PlayerOf("mada (smog)"), Is.EqualTo("mada"));
            Assert.That(PlayerOf("setsu123"), Is.EqualTo("setsu"));
            Assert.That(PlayerOf("Kor"), Is.EqualTo("kor"));
            // Nothing tells which of alpha and beta x1 is.
            Assert.That(PlayerOf("x1"), Is.Null);
            Assert.That(alts.AltsOfPlayers(DateTime.UnixEpoch)[table.FindPlayer("mada")!.Value], Is.EqualTo(new[] { "Mada", "mada (smog)" }));

            byte SideOfA(string replay) => games.Games
                .Where(game => table.Threads[table.Matches[game.Match].Thread].Links[game.Link].EndsWith(replay))
                .Select(game => alts.SideOfA(game, table.Matches[game.Match])).Single();
            Assert.That(SideOfA("gen9ou-101"), Is.EqualTo(1));
            Assert.That(SideOfA("gen9ou-102"), Is.EqualTo(1));
            Assert.That(SideOfA("gen9ou-103"), Is.EqualTo(0));
            Assert.That(SideOfA("gen9ou-104"), Is.EqualTo(2), "setsu is Player a and played side 2");

            var corrected = AltPlayers.Assign(games, new Overrides() { Alts = { ["X1"] = "Alpha" } });
            Assert.That(corrected.PlayerOf(games.Alts.Find("x1")), Is.EqualTo(table.FindPlayer("alpha")));
        }

        [Test]
        public void AWinnerTheParserGuessedIsNoWinner()
        {
            var guessed = ParserOutput.Match("2", "Camove Cash Cup II - Round 6", "splodge", "bbp", Server + "gen9nationaldex-102").Posted(2025, 10, 20).WonBy("bbp");
            guessed.WinnerGuessed = true;
            var table = ParserOutput.Table(
                ParserOutput.Match("1", "Camove Cash Cup II - Round 4", "splodge", "kor", Server + "gen9nationaldex-101").Posted(2025, 10, 6).WonBy("splodge"),
                guessed
            );

            Assert.That(table.Matches[MatchOf(table, "1", "splodge")].Winner, Is.EqualTo(1), "named by the thread");
            Assert.That(table.Matches[MatchOf(table, "2", "splodge")].Winner, Is.EqualTo(0), "guessed by the parser");
        }

        [Test]
        public void TwoSmogonUsersOfOnePlayerAreOnePlayer()
        {
            var table = ParserOutput.Table(new MatchTable(new Overrides() { Players = { ["Mada Alt"] = "mada" } }.PlayerAliases()),
                ParserOutput.Match("1", "SPL XVI - Week 1", "mada", "setsu", Server + "gen9ou-101").Posted(2025, 1, 1),
                ParserOutput.Match("2", "SPL XVI - Week 2", "mada alt", "kor", Server + "gen9ou-102").Posted(2025, 1, 8).WonBy("mada alt")
            );

            Assert.That(table.PlayerKeys, Is.EquivalentTo(new[] { "mada", "setsu", "kor" }));
            var match = table.Matches[MatchOf(table, "2", "mada")];
            Assert.That(match.Winner, Is.EqualTo(1));
        }

        [Test]
        public void TheOtherNamesOfAPokemonAreItsSpeciesAndFormsNotItsNickname()
        {
            static IEnumerable<string> Others(string name, string? form, params string[] altNames) =>
                TeamCodec.OtherNames(new Pokemon() { Name = name, FormName = form!, AltNames = [.. altNames] });

            Assert.That(Others("Landorus-Therian", null, "Landorus", "Elon Tusk", "Landorus-Therian, M"), Is.EqualTo(new[] { "Landorus" }));
            Assert.That(Others("Urshifu", "Urshifu-Rapid-Strike", "Urshifu-*"), Is.EqualTo(new[] { "Urshifu-*", "Urshifu-Rapid-Strike" }));
            Assert.That(Others("Necrozma-Dusk-Mane", null, "Necrozma", "Necrozma-Ultra", "DaVinki"), Is.EqualTo(new[] { "Necrozma", "Necrozma-Ultra" }), "a form it took in the Game");
            Assert.That(Others("Bisharp", null, "Tsareena"), Is.Empty, "a nickname that is another species");
            Assert.That(Others("Snorlax", null, "Snorlax Fan", "Snor", "snorlax"), Is.Empty);
            Assert.That(Others("Type: Null", null, "Type"), Is.Empty);
        }

        [Test]
        public void TheTeamsOfARunHoldMoreValuesThanSixteenBitsCount()
        {
            var games = new ScoutedGames(ParserOutput.Table(ParserOutput.Match("1", "Cup", "mada", "setsu", Server + "gen9ou-1")));

            var teams = Enumerable.Range(0, 70_000).Select(i => TeamCodec.Encode(new Team()
            {
                Pokemon = [new Pokemon() { Name = $"Species {i}", Item = $"Item {i}", Ability = $"Ability {i}", TeraType = $"Tera {i}", Moves = [$"Move {i}", "Protect"], Lead = i % 2 == 1 }],
            }, games)).ToList();

            var last = TeamCodec.Decode(teams[^1]).Single();
            Assert.That(
                (games.Species[last.Species], games.Items[last.Item], games.Abilities[last.Ability], games.Teras[last.Tera], games.Moves[last.Moves[0]], games.Moves[last.Moves[1]], last.Lead),
                Is.EqualTo(("Species 69999", "Item 69999", "Ability 69999", "Tera 69999", "Move 69999", "Protect", true)));
            Assert.That(TeamCodec.Decode(TeamCodec.Encode(new Team() { Pokemon = [new Pokemon() { Name = "Ditto" }] }, games)).Single(),
                Is.EqualTo(new TeamCodec.Member(games.Species.Find("Ditto"), -1, -1, -1, false, [], [])).Using<TeamCodec.Member>((a, b) =>
                    (a.Species, a.Item, a.Ability, a.Tera, a.Lead, a.Moves.Length, a.OtherNames.Length) == (b.Species, b.Item, b.Ability, b.Tera, b.Lead, b.Moves.Length, b.OtherNames.Length)));
        }

        [Test]
        public void AFormatFileHoldsAMatchWithAllItsGamesAlsoThoseInOtherFormats()
        {
            using var dir = new TempDirectory();
            var table = ParserOutput.Table(
                ParserOutput.Match("1", "Gen Cup - Finals", "mada", "setsu", Server + "gen9ou-102", Server + "gen8ou-101", Server + "gen9ou-103").Posted(2025, 1, 1).WonBy("setsu"),
                ParserOutput.Match("1", "Gen Cup - Finals", "kor", "alpha", Server + "gen9ou-104").Posted(2025, 1, 2)
            );
            File.WriteAllText(dir.File("categories.json"), """{ "categories": ["Other"], "fallback": "Other" }""");
            var rules = CategoryRules.Load(dir.File("categories.json"));
            var (tournaments, tournamentOfThread) = TournamentGrouping.Derive(table, null, rules, new Overrides());
            var games = new ScoutedGames(table);
            games.AddThread("1", Teams(
                ("gen9ou-102", "Mada", "Setsu", 2000, "Setsu"), ("gen8ou-101", "Mada", "Setsu", 1000, "Mada"),
                ("gen9ou-103", "Mada", "Setsu", 3000, "Setsu"), ("gen9ou-104", "Kor", "Alpha", 4000, "Kor")));

            MatchFiles.Write(dir.File("Matches"), games, tournaments, tournamentOfThread, rules, new Overrides(), new DateTime(2026, 11, 22, 3, 12, 45, DateTimeKind.Utc));

            JObject Read(string path) => JsonFile.Read(dir.File(Path.Combine("Matches", path)));
            var index = Read("index.json");
            Assert.That((string?)index["generated"], Is.EqualTo("2026-11-22T03:12:45Z"));
            Assert.That(index["formats"]!.Select(f => ((string?)f["id"], (string?)f["name"], (int)f["games"]!, (int)f["matches"]!, (int)f["lastDay"]!)),
                Is.EqualTo(new[] { ("gen9ou", "[Gen 9] OU", 3, 2, 0), ("gen8ou", "[Gen 8] OU", 1, 1, 0) }));
            foreach (var format in new[] { "gen9ou", "gen8ou" })
            {
                var file = Read($"Formats/{format}.json");
                Assert.That((string?)file["formats"]![0], Is.EqualTo(format), "the file's Format first");
                var finals = file["matches"]!.Single(match => (string?)file["players"]![(int)match[1]!]![0] == "mada");
                var replayIds = finals[5]!.Select(game => (string?)file["games"]![(int)game]![0]);
                Assert.That(replayIds, Is.EqualTo(new[] { "gen8ou-101", "gen9ou-102", "gen9ou-103" }), "in the order they were played");
                Assert.That((int)finals[3]!, Is.EqualTo(2), "setsu won the Match");
            }
            Assert.That(Read("Formats/gen8ou.json")["matches"], Has.Count.EqualTo(1));
            Assert.That(Read("Formats/gen9ou.json")["matches"], Has.Count.EqualTo(2));
        }

        [Test]
        public void APlayerFileHoldsThePlayersMatchesOfAllFormatsAndTournamentsAndNothingElse()
        {
            using var dir = new TempDirectory();
            // Longer than a file name may be, once its letters are escaped.
            var longKey = new string('é', 50);
            var table = ParserOutput.Table(
                ParserOutput.Match("1", "Gen Cup - Finals", "mada", "setsu", Server + "gen9ou-102", Server + "gen8ou-101").Posted(2025, 1, 1),
                ParserOutput.Match("1", "Gen Cup - Finals", "kor", longKey, Server + "gen9ou-104").Posted(2025, 1, 2),
                ParserOutput.Match("2", "Other Cup - Finals", "kor", "mada", Server + "gen7ou-105").Posted(2024, 1, 2)
            );
            File.WriteAllText(dir.File("categories.json"), """{ "categories": ["Other"], "fallback": "Other" }""");
            var rules = CategoryRules.Load(dir.File("categories.json"));
            var (tournaments, tournamentOfThread) = TournamentGrouping.Derive(table, null, rules, new Overrides());
            var games = new ScoutedGames(table);
            games.AddThread("1", Teams(
                ("gen9ou-102", "Mada", "Setsu", 2000, "Setsu"), ("gen8ou-101", "Mada", "Setsu", 1000, "Mada"),
                ("gen9ou-104", "Kor", "Long", 4000, "Kor")));
            games.AddThread("2", Teams(("gen7ou-105", "Kor", "Mada", 500, "Kor")));

            MatchFiles.Write(dir.File("Matches"), games, tournaments, tournamentOfThread, rules, new Overrides(), DateTime.UtcNow);

            JObject Read(string path) => JsonFile.Read(dir.File(Path.Combine("Matches", path)));
            // Each Match as its two Players and its replays, read through the tables of the file.
            List<string> Matches(JObject file) => file["matches"]!.Select(match =>
                $"{file["players"]![(int)match[1]!]![0]} vs {file["players"]![(int)match[2]!]![0]}: "
                + string.Join(" ", match[5]!.Select(game => (string?)file["games"]![(int)game]![0]))).ToList();

            var mada = Read("Players/mada.json");
            Assert.That(Matches(mada), Is.EqualTo(new[] { "kor vs mada: gen7ou-105", "mada vs setsu: gen8ou-101 gen9ou-102" }), "by day, over all Tournaments");
            Assert.That(mada["players"]!.Select(player => (string?)player[0]), Is.EquivalentTo(new[] { "kor", "mada", "setsu" }), "only those of the Matches");
            Assert.That(mada["formats"]!.Values<string>(), Is.EquivalentTo(new[] { "gen7ou", "gen8ou", "gen9ou" }));
            Assert.That(mada["games"], Has.Count.EqualTo(3));
            Assert.That(mada["games"]!.SelectMany(game => new[] { (int)game[6]!, (int)game[7]! }).Distinct().Count(), Is.EqualTo(mada["teams"]!.Count()), "only the Teams of its Games");
            Assert.That(Matches(Read("Players/setsu.json")), Is.EqualTo(new[] { "mada vs setsu: gen8ou-101 gen9ou-102" }));

            Assert.That(Directory.GetFiles(dir.File("Matches/Players")).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "mada.json", "setsu.json", "kor.json" }), "a key too long for a file name gets none");
            Assert.That(Read("players.json")["players"]!.Select(player => (string?)player[0]), Does.Contain(longKey));
        }

        [Test]
        public void PlayersJsonLeavesOutAltsNotUsedForThreeYearsExceptThePlayersOwnName()
        {
            using var dir = new TempDirectory();
            var now = new DateTime(2026, 12, 22, 16, 0, 0, DateTimeKind.Utc);
            // Three years as the app counts them: 3 * 365.25 days.
            var threeYearsAgo = (int)(now - DateTime.UnixEpoch).TotalSeconds - 94_672_800;
            var table = ParserOutput.Table(
                ParserOutput.Match("1", "Gen Cup - Finals", "alpha", "beta",
                    Server + "gen9ou-101", Server + "gen9ou-102", Server + "gen9ou-103", Server + "gen9ou-104").Posted(2023, 1, 1),
                ParserOutput.Match("1", "Gen Cup - Finals", "gamma", "delta", Server + "gen9ou-105").Posted(2023, 1, 2)
            );
            File.WriteAllText(dir.File("categories.json"), """{ "categories": ["Other"], "fallback": "Other" }""");
            var rules = CategoryRules.Load(dir.File("categories.json"));
            var (tournaments, tournamentOfThread) = TournamentGrouping.Derive(table, null, rules, new Overrides());
            var games = new ScoutedGames(table);
            games.AddThread("1", Teams(
                ("gen9ou-101", "Alpha", "beta old", threeYearsAgo - 1, "Alpha"),
                ("gen9ou-102", "Alpha", "beta edge", threeYearsAgo, "Alpha"),
                // One Showdown user, whose newest Game counts.
                ("gen9ou-103", "Alpha", "Beta New", threeYearsAgo - 5000, "Alpha"), ("gen9ou-104", "Alpha", "beta.new", threeYearsAgo + 5000, "Alpha"),
                ("gen9ou-105", "Gamma!", "delta old", threeYearsAgo - 9000, "Gamma!")));

            MatchFiles.Write(dir.File("Matches"), games, tournaments, tournamentOfThread, rules, new Overrides(), now);

            JObject Read(string path) => JsonFile.Read(dir.File(Path.Combine("Matches", path)));
            var alts = Read("players.json")["players"]!.ToDictionary(player => (string)player[0]!, player => player[2]!.Values<string>().ToArray());
            Assert.That(alts["beta"], Is.EqualTo(new[] { "beta edge", "beta.new" }));
            Assert.That(alts["gamma"], Is.EqualTo(new[] { "Gamma!" }), "the Player's own name, however old");
            Assert.That(alts["delta"], Is.Empty, "still a Player, without Alts");

            // The Games keep the names of the replay, and the old Alts still tell which side Player a played.
            foreach (var path in new[] { "Formats/gen9ou.json", "Tournaments/gen-cup.json", "Players/beta.json" })
            {
                var game = Read(path)["games"]!.Single(game => (string?)game[0] == "gen9ou-101");
                Assert.That(((string?)game[3], (string?)game[4], (int)game[8]!), Is.EqualTo(("Alpha", "beta old", 1)), path);
            }
        }

        // The app names the files the same way (playerPath in src/tournament/files.ts of replay-scouter-app).
        [TestCase("soulwind", "soulwind")]
        [TestCase("a-b_c9", "a-b_c9")]
        [TestCase("cl main", "cl~20main")]
        [TestCase("éric", "~c3~a9ric")]
        [TestCase("som/05", "som~2f05")]
        [TestCase("..", "~2e~2e")]
        [TestCase("sacri&#039;", "sacri~26~23039~3b")]
        [TestCase("miyami~~~", "miyami~7e~7e~7e")]
        [TestCase("Upper", "~55pper")]
        [TestCase("白", "~e7~99~bd")]
        public void NamesAPlayersFileByTheKey(string key, string name)
        {
            Assert.That(MatchFiles.PlayerFileName(key), Is.EqualTo(name));
        }

        [Test]
        public void AKeyWhoseFileNameWouldBeTooLongGetsNone()
        {
            Assert.That(MatchFiles.PlayerFileName(new string('a', 200)), Has.Length.EqualTo(200));
            Assert.That(MatchFiles.PlayerFileName(new string('a', 201)), Is.Null);
            Assert.That(MatchFiles.PlayerFileName(new string('é', 34)), Is.Null);
        }
    }
}
