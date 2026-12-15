using ShowdownReplayScouter.Core.Data;

namespace TournamentTeamCollector
{
    /// <summary>
    /// The details of a Game (<see cref="GameDetails"/>, read by ShowdownReplayScouter from the replay log) as one small
    /// array of indices into the tables of <see cref="ScoutedGames"/>, like a Team in <see cref="TeamCodec"/>: the turns,
    /// the end (<see cref="Ends"/>), whether the Game had a team preview, then per side the leads, the Pokémon brought, the
    /// faints with their turns and the Terastallization.
    /// </summary>
    public static class GameDetailsCodec
    {
        /// <summary>How a Game ended, by its number in the files: 0 is a Game the log shows no end of.</summary>
        public static IReadOnlyList<string> Ends => EndNames;

        private static readonly string[] EndNames = [GameEnds.Unfinished, GameEnds.Faint, GameEnds.Forfeit, GameEnds.Timer, GameEnds.Tie];

        public readonly record struct Faint(int Species, int Turn);

        /// <summary>One side of a Game; species and Tera type are indices, -1 for none.</summary>
        public readonly record struct Side(int[] Leads, int[] Brought, Faint[] Faints, int TeraSpecies, int TeraType, int TeraTurn);

        public readonly record struct Details(int Turns, int End, bool TeamPreview, Side Side1, Side Side2);

        /// <summary>The details encoded, null for a Game without them.</summary>
        public static int[]? Encode(GameDetails? details, ScoutedGames tables)
        {
            if (details == null)
            {
                return null;
            }
            var values = new List<int>(32) { details.Turns, Math.Max(0, Array.IndexOf(EndNames, details.End)), details.TeamPreview ? 1 : 0 };
            foreach (var side in new[] { "p1", "p2" })
            {
                var sideDetails = (details.Sides ?? []).FirstOrDefault(entry => entry.Side == side);
                AddNames(values, sideDetails?.Leads, tables);
                AddNames(values, sideDetails?.Brought, tables);
                var faints = (details.Faints ?? []).Where(faint => faint.Side == side).ToList();
                values.Add(faints.Count);
                foreach (var faint in faints)
                {
                    values.Add(tables.Species.Intern(faint.Pokemon));
                    values.Add(faint.Turn);
                }
                var tera = sideDetails?.Tera;
                values.Add(tables.Species.Intern(tera?.Pokemon));
                values.Add(tables.Teras.Intern(tera?.Type));
                values.Add(tera?.Turn ?? 0);
            }
            return [.. values];
        }

        public static Details Decode(int[] details)
        {
            var i = 3;
            return new Details(details[0], details[1], details[2] == 1, DecodeSide(details, ref i), DecodeSide(details, ref i));
        }

        private static void AddNames(List<int> values, IList<string>? names, ScoutedGames tables)
        {
            var interned = (names ?? []).Select(tables.Species.Intern).Where(index => index >= 0).ToList();
            values.Add(interned.Count);
            values.AddRange(interned);
        }

        private static Side DecodeSide(int[] details, ref int i)
        {
            var leads = Names(details, ref i);
            var brought = Names(details, ref i);
            var faints = new Faint[details[i++]];
            for (var f = 0; f < faints.Length; f++, i += 2)
            {
                faints[f] = new Faint(details[i], details[i + 1]);
            }
            var side = new Side(leads, brought, faints, details[i], details[i + 1], details[i + 2]);
            i += 3;
            return side;
        }

        private static int[] Names(int[] details, ref int i)
        {
            var names = details.AsSpan(i + 1, details[i]).ToArray();
            i += names.Length + 1;
            return names;
        }
    }
}
