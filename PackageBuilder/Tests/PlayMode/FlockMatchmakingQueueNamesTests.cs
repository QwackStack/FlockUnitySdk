using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using Flock.Tests.Support;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Flock.Tests.PlayMode
{
    // Finding a matchmaking queue by name while the queue list is still on its way: PlayMode, so a held read's answer reaches
    // its callers through the player loop.
    public class FlockMatchmakingQueueNamesTests
    {
        private const string Queues = "matchmaking/queues";
        private const string List =
            "{\"error\":{\"code\":null},\"response\":{\"message\":null,\"code\":null},\"result\":["
            + "{\"id\":\"01M46J2MG533AXD49SBPTEPBRM\",\"name\":\"spike-three\",\"game_id\":\"01KVCSANMD9V0CRW85ADE1WJA1\",\"min_players\":3,\"max_players\":3,\"allowed_segments\":[],\"criteria\":{},\"data\":{},\"created_at\":\"2026-10-05T17:34:09.925902\",\"updated_at\":\"2026-10-05T17:34:09.925907\"},"
            + "{\"id\":\"01M4AFMDXH35GY8S6MWXQ7AYBD\",\"name\":\"casual\",\"game_id\":\"01KVCSANMD9V0CRW85ADE1WJA1\",\"min_players\":2,\"max_players\":4,\"allowed_segments\":[],\"criteria\":{},\"data\":{},\"created_at\":\"2026-10-07T06:08:25.009368\",\"updated_at\":\"2026-10-07T06:08:25.009372\"}]}";

        private FlockTestClient _h;

        [SetUp]
        public void SetUp()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Transport.ReleaseGate();
            _h?.Dispose();
            _h = null;
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
        }

        private FlockFakeTransport HeldList()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(Queues, FlockFakeTransport.Ok(List));
            transport.GateNext(Queues);
            _h = FlockTestClient.Create(transport);
            return transport;
        }

        [UnityTest]
        public IEnumerator TwoFindsAtOnce_ShareOneRead()
        {
            FlockFakeTransport transport = HeldList();
            Task<string> casual = _h.Client.Multiplayer.FindQueueIdAsync("casual", CancellationToken.None);
            Task<string> spikeThree = _h.Client.Multiplayer.FindQueueIdAsync("spike-three", CancellationToken.None);
            yield return FlockTestWait.Until(() => transport.CountTo(Queues) == 1, "The list was asked for");
            yield return null;
            Assert.AreEqual(1, transport.CountTo(Queues), "The second find waits on the first one's read");

            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => casual.IsCompleted && spikeThree.IsCompleted, "Both finds ended");

            Assert.AreEqual("01M4AFMDXH35GY8S6MWXQ7AYBD", casual.Result);
            Assert.AreEqual("01M46J2MG533AXD49SBPTEPBRM", spikeThree.Result);
            Assert.AreEqual(1, transport.CountTo(Queues));
        }

        [UnityTest]
        public IEnumerator AFindGivenUp_StopsWaitingAtOnce_AndTheReadIsStillKept()
        {
            FlockFakeTransport transport = HeldList();
            CancellationTokenSource givenUp = new CancellationTokenSource();
            Task<string> abandoned = _h.Client.Multiplayer.FindQueueIdAsync("casual", givenUp.Token);
            yield return FlockTestWait.Until(() => transport.CountTo(Queues) == 1, "The list was asked for");

            givenUp.Cancel();
            yield return FlockTestWait.Until(() => abandoned.IsCompleted, "The find stopped waiting while the list was still on its way", 2f);
            Assert.IsTrue(abandoned.IsCanceled, "A find given up ends as cancelled");

            transport.ReleaseGate();
            yield return null;
            yield return null;
            Task<string> later = _h.Client.Multiplayer.FindQueueIdAsync("casual", CancellationToken.None);
            yield return FlockTestWait.Until(() => later.IsCompleted, "The later find ended");

            Assert.AreEqual("01M4AFMDXH35GY8S6MWXQ7AYBD", later.Result);
            Assert.AreEqual(1, transport.CountTo(Queues), "The read the first find gave up on was kept for the next");
            givenUp.Dispose();
        }

        private static string Queue(int number) => "{\"id\":\"q" + number + "\",\"name\":\"queue-" + number + "\",\"min_players\":2,\"max_players\":4,\"team_count\":2,\"team_size\":2,\"data\":{\"ranked\":true}}";

        private static string Some(int first, int count)
        {
            string[] queues = new string[count];
            for (int i = 0; i < count; i++)
                queues[i] = Queue(first + i);
            return string.Join(",", queues);
        }

        [UnityTest]
        public IEnumerator QueuesPastTheMostOneReadLists_AreReadToo([Values(199, 200, 201, 400)] int made)
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.Default(request =>
            {
                if (!request.Url.Contains("/page?"))
                    return FlockFakeTransport.Ok("{\"result\":[" + Some(1, System.Math.Min(made, 200)) + "]}");
                int page = int.Parse(System.Text.RegularExpressions.Regex.Match(request.Url, "page=(\\d+)").Groups[1].Value);
                int left = System.Math.Max(0, System.Math.Min(200, made - (page - 1) * 200));
                return FlockFakeTransport.Ok("{\"items\":[" + Some((page - 1) * 200 + 1, left) + "],\"total\":" + made + ",\"page\":" + page + ",\"limit\":200}");
            });
            _h = FlockTestClient.Create(transport);
            Task<System.Collections.Generic.IReadOnlyList<Flock.Providers.FlockMatchmakingQueue>> listed = _h.Client.Multiplayer.GetMatchmakingQueuesAsync();
            yield return FlockTestWait.Until(() => listed.IsCompleted, "listed");
            Assert.AreEqual(made, listed.Result.Count);
            Assert.AreEqual(made < 200 ? 1 : made < 400 ? 2 : 3, transport.Requests.Count, "A page is read only after a full one");
            Flock.Providers.FlockMatchmakingQueue last = listed.Result[made - 1];
            Assert.AreEqual("queue-" + made, last.Name);
            Assert.AreEqual(2, last.MinPlayers);
            Assert.AreEqual(4, last.MaxPlayers);
            Assert.AreEqual(2, last.TeamCount);
            Assert.AreEqual(2, last.TeamSize);
            Assert.IsTrue(last.TryGetData("ranked", out bool ranked) && ranked);
            Task<string> found = _h.Client.Multiplayer.FindQueueIdAsync("queue-" + made, CancellationToken.None);
            yield return FlockTestWait.Until(() => found.IsCompleted, "found by its name");
            Assert.AreEqual("q" + made, found.Result);
        }
    }
}
