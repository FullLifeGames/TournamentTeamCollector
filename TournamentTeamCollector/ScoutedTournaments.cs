using Newtonsoft.Json;
using ShowdownReplayScouter.Core.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace TournamentTeamCollector
{
    /// <summary>
    /// Which tournaments of the last complete run the next run takes over instead of scouting their replays again, kept in
    /// <see cref="FileName"/> next to the outputs. The teams of a tournament depend only on its replays, which do not change
    /// once played, and on the scouter. Scouting all 27,600 tournaments again reads 470,000 analysed replays back from the
    /// replay database, one random read in a 7 GB file each: about three hours a run on devbox. Taking over the tournaments
    /// that did not change reads their <c>Tournaments/&lt;thread id&gt;.json</c> of the last run instead.
    /// <para>
    /// A tournament is taken over when it has the same replays as in the last run, the scouter and <see cref="TeamsVersion"/>
    /// are the same, and the last run answered all its replays without the server. The order of the replays does not count:
    /// TournamentParser parses threads in parallel and lists them in another order each run, and a run that scouts a
    /// tournament again puts its teams in that order as well. One that sent a
    /// request (a new replay, or one that gives no team and so is asked for in every run) is scouted again in the next run.
    /// One with replays known to be gone is taken over for <see cref="RunOptions.MissingReplayRecheck"/>, so that the gone
    /// replays are still asked for again, within twice that time.
    /// </para>
    /// </summary>
    public sealed class ScoutedTournaments
    {
        public const string FileName = "scouted-tournaments.json";

        /// <summary>
        /// Raise it when the collector changes how it makes the teams of a tournament from its replays: the next run then
        /// scouts every tournament again. A new version of ShowdownReplayScouter does the same by itself.
        /// </summary>
        public const int TeamsVersion = 1;

        /// <summary>The collector's and the scouter's version the teams were made with.</summary>
        public static readonly string CurrentVersion = $"{TeamsVersion}+{ScouterVersion()}";

        private static readonly JsonSerializer Serializer = new();

        public string Version { get; set; } = CurrentVersion;

        /// <summary>Thread id to the tournament's replays when it was scouted.</summary>
        public Dictionary<string, Entry> Tournaments { get; set; } = [];

        public sealed class Entry
        {
            /// <summary>SHA-256 of the replay links, sorted.</summary>
            public string Replays { get; set; } = "";

            /// <summary>Until when the teams can be taken over; null for always.</summary>
            public DateTimeOffset? Until { get; set; }
        }

        /// <summary>The tournaments recorded in the output folder; none if there is no file or it is of another version.</summary>
        public static ScoutedTournaments Load(string outputDirectory)
        {
            var path = Path.Combine(outputDirectory, FileName);
            if (!File.Exists(path))
            {
                return new ScoutedTournaments();
            }
            try
            {
                using var reader = new JsonTextReader(File.OpenText(path));
                var loaded = Serializer.Deserialize<ScoutedTournaments>(reader);
                if (loaded?.Version == CurrentVersion)
                {
                    return loaded;
                }
                Console.WriteLine($"{FileName} is of version {loaded?.Version}, not {CurrentVersion}: every tournament is scouted again");
            }
            catch (JsonException e)
            {
                Console.Error.WriteLine($"{path} cannot be read ({e.Message}): every tournament is scouted again");
            }
            return new ScoutedTournaments();
        }

        /// <summary>
        /// The teams of the last run, if the tournament can be taken over, recorded in <paramref name="next"/> as they were;
        /// null if it has to be scouted.
        /// </summary>
        public List<Team>? TakeOver(string id, ThreadWithReplays tournament, string outputDirectory, DateTimeOffset now, ScoutedTournaments next)
        {
            if (!Tournaments.TryGetValue(id, out var entry)
                || entry.Replays != Fingerprint(tournament.Replays)
                || entry.Until is DateTimeOffset until && until <= now)
            {
                return null;
            }
            var path = Path.Combine(outputDirectory, OutputWriter.TournamentsFolder, $"{id}.json");
            if (!File.Exists(path))
            {
                return null;
            }
            try
            {
                using var reader = new JsonTextReader(File.OpenText(path));
                if (Serializer.Deserialize<StoredTeams>(reader)?.Teams is not List<Team> teams)
                {
                    return null;
                }
                next.Tournaments[id] = entry;
                return teams;
            }
            catch (JsonException e)
            {
                Console.Error.WriteLine($"{path} cannot be read ({e.Message}): scouting the tournament again");
                return null;
            }
        }

        /// <summary>Records a tournament this run made the teams of, for the next run.</summary>
        public void Record(string id, ThreadWithReplays tournament, DateTimeOffset? until) =>
            Tournaments[id] = new Entry() { Replays = Fingerprint(tournament.Replays), Until = until };

        public void Write(string path)
        {
            using var file = File.CreateText(path);
            Serializer.Serialize(file, this);
        }

        private static string Fingerprint(IEnumerable<string> replays) =>
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', replays.Order(StringComparer.Ordinal)))));

        /// <summary>The scouter's informational version carries the commit it was built from.</summary>
        private static string ScouterVersion()
        {
            var assembly = typeof(Team).Assembly;
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.ManifestModule.ModuleVersionId.ToString();
        }

        /// <summary>The teams of a <c>Tournaments/&lt;thread id&gt;.json</c>; its formatted outputs are made again.</summary>
        private sealed class StoredTeams
        {
            public List<Team>? Teams { get; set; }
        }
    }
}
