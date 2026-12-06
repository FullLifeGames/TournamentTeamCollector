using System.Net;
using System.Text;

namespace TournamentTeamCollector
{
    /// <summary>
    /// Sits in front of <see cref="ReplayRequestGuard"/>: answers a replay request from the <see cref="ReplayLogStore"/>
    /// when it holds the replay, and stores each replay the server sends. A replay read from the store is no request:
    /// it counts neither for the request limit nor for <see cref="ReplayRequestGuard.Sent"/>, so a tournament read from it
    /// is taken over in the next run like one read from the replay database.
    /// </summary>
    public sealed class ReplayLogHandler(ReplayLogStore store, HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        private int _read;
        private int _stored;

        /// <summary>Replays answered from the store.</summary>
        public int Read => Volatile.Read(ref _read);

        /// <summary>Replays the server sent and the store took.</summary>
        public int Stored => Volatile.Read(ref _stored);

        public override string ToString() => $"Replay logs: {Read} read from the log store, {Stored} stored";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Key(request) is not string key)
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            if (store.Read(key) is string stored)
            {
                Interlocked.Increment(ref _read);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(stored, Encoding.UTF8, "application/json"),
                    RequestMessage = request,
                };
            }

            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                // Buffers the content: the scouter reads it again.
                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                // The server sometimes answers with an HTML page; the scouter asks again then.
                if (json.StartsWith('{'))
                {
                    store.Write(key, json);
                    Interlocked.Increment(ref _stored);
                }
            }
            return response;
        }

        /// <summary>The replay a request asks for (its JSON link without query), null for any other request.</summary>
        private static string? Key(HttpRequestMessage request) =>
            request.Method == HttpMethod.Get && request.RequestUri is Uri uri && uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal)
                ? uri.GetLeftPart(UriPartial.Path)
                : null;
    }
}
