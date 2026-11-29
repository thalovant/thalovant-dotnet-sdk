using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Thalovant.Sdk.Tests
{
    /// <summary>
    /// How an ask ends when nothing is said, against the vectors every SDK shares:
    /// contracts/conformance/no-reply-vectors.json in the Python SDK, vendored
    /// here and pinned by the parity contract. Handled with nothing said is its
    /// own kind of timeout, and a hub that never said it finished is a plain one.
    /// </summary>
    [Collection("Runtime deadlines")]
    public sealed class NoReplyVectorTests
    {
        private static JsonNode Vectors(string name) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)))!;

        private static JsonArray Cases => Vectors("no-reply-vectors.json")["cases"]!.AsArray();

        public static TheoryData<string> CaseNames()
        {
            var names = new TheoryData<string>();
            foreach (var item in Cases) names.Add(item!["name"]!.GetValue<string>());
            return names;
        }

        [Theory]
        [MemberData(nameof(CaseNames))]
        public async Task AnAskEndsTheWayItsVectorNames(string name)
        {
            var vector = Cases.Single(item => item!["name"]!.GetValue<string>() == name)!;
            var query = vector["transport"]!.GetValue<string>() == "query";
            var fake = new RuntimeTests.Fake();
            using var client = RuntimeTests.Client(fake);
            void Play(string? requestId)
            {
                foreach (var item in vector["events"]!.AsArray())
                {
                    var type = item!["type"]!.GetValue<string>();
                    var data = item["data"]!.AsObject();
                    if (query) fake.ReplyData("fixture", type, data);
                    else fake.DeliverData(type, data, requestId);
                }
            }
            if (query) fake.QueryAnswer = _ => Play(null);
            else fake.BusAnswer = context => Play((string?)context["request_id"]);

            var deadline = TimeSpan.FromMilliseconds(500);
            Task<ThalovantReply> Ask() => query
                ? client.QueryAsync("stop", deadline, queryId: "fixture")
                : client.AskAsync("stop", deadline);

            var expect = vector["expect"]!;
            var kind = expect["kind"]!.GetValue<string>();
            if (kind == "reply")
            {
                Assert.Equal(expect["text"]!.GetValue<string>(), (await Ask()).Text);
                return;
            }
            var error = await Assert.ThrowsAnyAsync<Exception>(Ask);
            switch (kind)
            {
                case "no_reply":
                    Assert.IsType<ThalovantNoReplyException>(error);
                    // Still a timeout to whatever caught one before.
                    Assert.IsAssignableFrom<ThalovantTimeoutException>(error);
                    Assert.IsAssignableFrom<IThalovantTimeout>(error);
                    break;
                case "timeout":
                    // Exactly the plain one: the hub never said it finished, and
                    // the words must not say it did.
                    Assert.IsType<ThalovantTimeoutException>(error);
                    Assert.Contains("did not", error.Message);
                    Assert.DoesNotContain("without a speak reply", error.Message);
                    Assert.DoesNotContain("handled the utterance", error.Message);
                    break;
                case "unanswered":
                    Assert.IsType<ThalovantUnansweredException>(error);
                    break;
                default:
                    Assert.Fail($"{name}: unknown expectation {kind}");
                    break;
            }
        }

        [Fact]
        public void TheVectorsCoverBothTransportsAndBothSilences()
        {
            // A copy that quietly lost a case would still pass.
            var shapes = Cases.Select(item => $"{item!["transport"]!.GetValue<string>()}/{item["expect"]!["kind"]!.GetValue<string>()}").ToHashSet();
            foreach (var shape in new[] { "bus/no_reply", "bus/timeout", "bus/reply", "bus/unanswered", "query/no_reply", "query/timeout" })
                Assert.Contains(shape, shapes);
        }

        /// <summary>A hub that sends other events and never says it finished is not a finished one.</summary>
        [Theory][InlineData(false)][InlineData(true)]
        public async Task AnythingShortOfFinishedIsAPlainTimeout(bool query)
        {
            var fake = new RuntimeTests.Fake();
            using var client = RuntimeTests.Client(fake);
            // On a query, ovos.utterance.handled is not the end: hive.query.complete is.
            fake.QueryAnswer = _ => fake.Reply("q", ThalovantEvents.UtteranceHandled);
            fake.BusAnswer = context => fake.Deliver(ThalovantEvents.AudioQueue, request: (string?)context["request_id"]);
            var error = await Assert.ThrowsAnyAsync<ThalovantTimeoutException>(() => query
                ? client.QueryAsync("stop", TimeSpan.FromMilliseconds(100), queryId: "q")
                : client.AskAsync("stop", TimeSpan.FromMilliseconds(100)));
            Assert.IsType<ThalovantTimeoutException>(error);
        }

        /// <summary>
        /// The session keeps its client on a silent turn, so what that turn says about
        /// the conversation has to be recorded, or the next ask sends what it replaced.
        /// </summary>
        [Theory][InlineData(null)][InlineData("new.skill")]
        public async Task ASilentTurnsConversationStateTravelsWithTheNextAsk(string? left)
        {
            var fake = new RuntimeTests.Fake();
            var turn = 0;
            fake.BusAnswer = context =>
            {
                var request = (string?)context["request_id"];
                var skill = ++turn == 1 ? "old.skill" : left;
                var session = new JsonObject { ["session_id"] = "conversation" };
                if (skill != null) session["active_skills"] = new JsonArray(skill);
                if (turn == 1) fake.DeliverData("speak", new JsonObject { ["utterance"] = "which one?" }, request);
                fake.DeliverData(ThalovantEvents.UtteranceHandled, new JsonObject(), request, new JsonObject { ["session"] = session });
            };
            await using var session = new HubSession(_ => Task.FromResult(RuntimeTests.Client(fake)), warm: false);
            Task<ThalovantReply> Ask(string text) => session.AskAsync(text, TimeSpan.FromSeconds(2), sessionId: "conversation",
                replySettle: TimeSpan.FromMilliseconds(50));
            string? Sent(int index) => fake.Emitted[index].Context["session"]!["active_skills"]?.ToJsonString();

            await Ask("play something");
            await Assert.ThrowsAsync<ThalovantNoReplyException>(() => Ask("stop"));
            await Assert.ThrowsAsync<ThalovantNoReplyException>(() => Ask("and now"));

            Assert.Equal("[\"old.skill\"]", Sent(1));
            Assert.Equal(left == null ? null : "[\"new.skill\"]", Sent(2));
        }

        [Theory][InlineData(false)][InlineData(true)]
        public async Task AHubSessionKeepsItsLinkOnNoReplyAndDropsItOnATimeout(bool finished)
        {
            var fake = new RuntimeTests.Fake();
            fake.BusAnswer = context =>
            {
                if (finished) fake.Deliver(ThalovantEvents.UtteranceHandled, request: (string?)context["request_id"]);
            };
            var builds = 0;
            await using var session = new HubSession(_ => { builds++; return Task.FromResult(RuntimeTests.Client(fake)); }, warm: false);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var error = await Assert.ThrowsAnyAsync<ThalovantTimeoutException>(() => session.AskAsync("stop", TimeSpan.FromMilliseconds(100)));
                Assert.Equal(finished, error is ThalovantNoReplyException);
                Assert.Equal(finished, session.Held);
                Assert.Equal(finished, fake.Connected);
            }
            Assert.Equal(finished ? 1 : 2, builds);
        }
    }
}
