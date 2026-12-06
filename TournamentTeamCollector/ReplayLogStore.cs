using Microsoft.Data.Sqlite;
using System.IO.Compression;
using System.Text;

namespace TournamentTeamCollector
{
    /// <summary>
    /// The replays as the server sent them (the JSON with the battle log), compressed with Brotli, in a file of their own.
    /// The replay database keeps only what ShowdownReplayScouter read from a replay, so a scouter that reads more (1.16
    /// reads the Game details) had to download every replay again; with the logs kept, it reads them from here
    /// (<see cref="ReplayLogHandler"/>). A replay is about 17 KB, 3 KB compressed. It is not the replay database, which
    /// is backed up every week: losing the logs costs only downloads.
    /// </summary>
    public sealed class ReplayLogStore : IDisposable
    {
        // Quality 5 compresses a replay in about a millisecond, to within a few percent of the best.
        private const int Quality = 5;
        private const int Window = 22;

        private readonly SqliteConnection _connection;
        private readonly SqliteCommand _read;
        private readonly SqliteCommand _write;
        private readonly Lock _lock = new();

        public ReplayLogStore(string path)
        {
            _connection = new SqliteConnection(new SqliteConnectionStringBuilder() { DataSource = path }.ToString());
            _connection.Open();
            using (var setup = _connection.CreateCommand())
            {
                setup.CommandText = """
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = NORMAL;
                    CREATE TABLE IF NOT EXISTS replays (url TEXT PRIMARY KEY, json BLOB NOT NULL);
                    """;
                setup.ExecuteNonQuery();
            }
            _read = _connection.CreateCommand();
            _read.CommandText = "SELECT json FROM replays WHERE url = $url";
            _read.Parameters.Add("$url", SqliteType.Text);
            _write = _connection.CreateCommand();
            _write.CommandText = "INSERT OR REPLACE INTO replays (url, json) VALUES ($url, $json)";
            _write.Parameters.Add("$url", SqliteType.Text);
            _write.Parameters.Add("$json", SqliteType.Blob);
        }

        /// <summary>The replay as stored, null if it is not.</summary>
        public string? Read(string url)
        {
            byte[]? compressed;
            lock (_lock)
            {
                _read.Parameters["$url"].Value = url;
                compressed = _read.ExecuteScalar() as byte[];
            }
            if (compressed == null)
            {
                return null;
            }
            using var brotli = new BrotliStream(new MemoryStream(compressed), CompressionMode.Decompress);
            using var reader = new StreamReader(brotli, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        public void Write(string url, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            var compressed = new byte[BrotliEncoder.GetMaxCompressedLength(bytes.Length)];
            if (!BrotliEncoder.TryCompress(bytes, compressed, out var length, Quality, Window))
            {
                throw new InvalidDataException($"The replay {url} cannot be compressed");
            }
            lock (_lock)
            {
                _write.Parameters["$url"].Value = url;
                _write.Parameters["$json"].Value = compressed.AsSpan(0, length).ToArray();
                _write.ExecuteNonQuery();
            }
        }

        public void Dispose()
        {
            _read.Dispose();
            _write.Dispose();
            _connection.Dispose();
        }
    }
}
