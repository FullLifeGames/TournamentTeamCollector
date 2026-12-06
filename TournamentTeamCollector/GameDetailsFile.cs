using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using ShowdownReplayScouter.Core.Data;
using System.Reflection;

namespace TournamentTeamCollector
{
    /// <summary>
    /// The Game details of a tournament's replays, kept in <c>GameDetails/&lt;thread id&gt;.json</c> next to the outputs
    /// (replay id to <see cref="GameDetails"/>). They are not in the outputs for the site: <c>output.json</c>,
    /// <c>newOutput.json</c> and <c>Tournaments/</c> stay as they were before the details (<see cref="SiteSerializer"/>),
    /// and <c>Matches/</c> shows them. A run that takes over a tournament reads its teams from <c>Tournaments/</c> and
    /// their details from here.
    /// </summary>
    public static class GameDetailsFile
    {
        public const string Folder = "GameDetails";

        private static readonly JsonSerializer Serializer = new() { NullValueHandling = NullValueHandling.Ignore };

        /// <summary>Writes the details of the teams' replays, if any replay has them.</summary>
        public static void Write(string path, IEnumerable<Team> teams)
        {
            var details = new SortedDictionary<string, GameDetails>(StringComparer.Ordinal);
            foreach (var replay in teams.SelectMany(team => team.Replays ?? []))
            {
                if (replay.Details != null && Key(replay) is string key)
                {
                    details.TryAdd(key, replay.Details);
                }
            }
            if (details.Count == 0)
            {
                return;
            }
            using var file = File.CreateText(path);
            Serializer.Serialize(file, details);
        }

        /// <summary>Gives the teams' replays their details from the file, if there is one.</summary>
        public static void Attach(string path, IEnumerable<Team> teams)
        {
            if (!File.Exists(path))
            {
                return;
            }
            Dictionary<string, GameDetails>? details;
            using (var reader = new JsonTextReader(File.OpenText(path)))
            {
                details = Serializer.Deserialize<Dictionary<string, GameDetails>>(reader);
            }
            if (details == null)
            {
                return;
            }
            foreach (var replay in teams.SelectMany(team => team.Replays ?? []))
            {
                if (Key(replay) is string key && details.TryGetValue(key, out var found))
                {
                    replay.Details = found;
                }
            }
        }

        private static string? Key(Replay replay) => string.IsNullOrEmpty(replay.Id) ? replay.Link?.OriginalString : replay.Id;

        /// <summary>Serializes the outputs for the site without the Game details of the replays.</summary>
        public static JsonSerializer SiteSerializer() => new() { ContractResolver = WithoutDetails.Instance };

        private sealed class WithoutDetails : DefaultContractResolver
        {
            // One instance: a resolver caches the contracts it made.
            public static readonly WithoutDetails Instance = new();

            protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
            {
                var property = base.CreateProperty(member, memberSerialization);
                if (property.DeclaringType == typeof(Replay) && property.UnderlyingName == nameof(Replay.Details))
                {
                    property.ShouldSerialize = _ => false;
                }
                return property;
            }
        }
    }
}
