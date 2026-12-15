using NUnit.Framework;
using System.Net;

namespace TournamentTeamCollector.Tests
{
    public class ReplayLogTests
    {
        private const string Replay = "https://replay.pokemonshowdown.com/smogtours-gen9ou-848010.json";
        private const string GoneReplay = "https://replay.pokemonshowdown.com/gen8ou-1369777628.json";
        private const string BusyReplay = "https://replay.pokemonshowdown.com/gen8ou-1369777629.json";

        private TempDirectory _dir = null!;
        private string _json = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = new TempDirectory();
            _json = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "smogtours-gen9ou-848010.json"));
        }

        [TearDown]
        public void TearDown() => _dir.Dispose();

        [Test]
        public void TheStoreKeepsAReplayAsTheServerSentIt()
        {
            using (var store = new ReplayLogStore(_dir.File("logs.db")))
            {
                store.Write(Replay, _json);

                Assert.That(store.Read(Replay), Is.EqualTo(_json));
                Assert.That(store.Read(GoneReplay), Is.Null);
            }
            using var reopened = new ReplayLogStore(_dir.File("logs.db"));
            Assert.That(reopened.Read(Replay), Is.EqualTo(_json));
        }

        [Test]
        public async Task TheHandlerAnswersAReplayItStoredWithoutTheServer()
        {
            var server = new FakeReplayServer().Serve(Replay, _json).Answer(GoneReplay, HttpStatusCode.NotFound).Serve(BusyReplay, "<html>busy</html>");
            using var store = new ReplayLogStore(_dir.File("logs.db"));
            using var handler = new ReplayLogHandler(store, server);
            using var client = new HttpClient(handler, disposeHandler: false);

            for (var i = 0; i < 2; i++)
            {
                Assert.That(await client.GetStringAsync(Replay), Is.EqualTo(_json));
                Assert.That((await client.GetAsync(GoneReplay)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(await client.GetStringAsync(BusyReplay), Does.StartWith("<html>"));
            }

            Assert.That(server.Requests, Is.EqualTo(new[] { Replay, GoneReplay, BusyReplay, GoneReplay, BusyReplay }), "only what the server sent as a replay is stored");
            Assert.That((handler.Read, handler.Stored), Is.EqualTo((1, 1)));
        }
    }
}
