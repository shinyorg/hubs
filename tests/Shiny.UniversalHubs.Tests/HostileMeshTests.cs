using System.Collections.Concurrent;

namespace Shiny.UniversalHubs.Tests;

[Collection(HostileInput.Name)]
public class HostileMeshTests : MeshTestBase
{
    /// <summary>
    /// Everything a node takes from its neighbours arrives wrong now and then: links may end and come back, and what a node
    /// didn't write is never delivered
    /// </summary>
    [Fact]
    public async Task AMeshSurvivesACorruptedAir()
    {
        var (a, b, c) = await this.Three();
        var random = new Random(4);
        var blunders = new ConcurrentDictionary<string, int>();
        var sent = new List<string>();
        using (HostileInputTests.WatchForBlunders(blunders))
        {
            this.air.Garbled = (_, _, message) =>
            {
                lock (random)
                    return random.Next(12) == 0 ? HostileInputTests.Corrupt(random, message) : message;
            };
            for (var i = 0; i < 150; i++)
            {
                sent.Add($"m{i}");
                foreach (var call in new Func<Task>[] { () => a.All.Say($"m{i}"), () => a.To(c).Whisper($"m{i}"), () => a.To(b).Shout($"m{i}", Token), () => c.To(a).Photo(HubFile.FromStream(new MemoryStream(Bytes(9000)), "p")) })
                    _ = Quietly(call);
                await Task.Delay(10, Token);
            }
            this.air.Garbled = null;

            // it heals by itself once the air is clean
            await WaitFor(() => a.IsLinkedTo(b) && b.IsLinkedTo(a) && b.IsLinkedTo(c) && c.IsLinkedTo(b), 30000);
            await WaitFor(() =>
            {
                _ = Quietly(() => a.All.Say("after"));
                return c.Inbox.Said.Contains("after");
            }, 45000);
            await a.To(c).Whisper("after");
        }
        Assert.True(blunders.IsEmpty, String.Join('\n', blunders.Take(20)));
        HostileInputTests.AssertNothingEscaped();

        sent.Add("after");
        foreach (var heard in b.Inbox.Heard.Concat(c.Inbox.Heard))
        {
            Assert.Contains(heard.Text, sent);
            Assert.Equal(a.Id, heard.Context.NodeId);
        }
        Assert.All(a.Inbox.Files, x => Assert.Equal(Bytes(9000), x.Bytes));

        static async Task Quietly(Func<Task> call)
        {
            try
            {
                await call();
            }
            catch (Exception)
            {
                // lost on the way, and said so
            }
        }
    }
}
