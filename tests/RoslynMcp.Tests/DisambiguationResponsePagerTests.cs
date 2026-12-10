using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class DisambiguationResponsePagerTests
{
    [TestMethod]
    public void DisambiguationResponsePager_HighFanOutLongLabels_StaysWithinBudget_AndContinues()
    {
        const int budget = 4_096;
        const int total = 120;
        var pager = new DisambiguationResponsePager(budget);
        var candidates = new List<JsonObject>(total);
        for (var i = 0; i < total; i++)
        {
            candidates.Add(new JsonObject
            {
                ["label"] = $"RéférenceCandidate{i}({new string('é', 64)})",
                ["symbolHandle"] = Convert.ToBase64String(Encoding.UTF8.GetBytes($"handle-{i}")),
                ["kind"] = "Method",
            });
        }

        var seenHandles = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        var pageCount = 0;
        do
        {
            var json = pager.Page("Paging.Target.Format", candidates, offset);
            Assert.IsTrue(Encoding.UTF8.GetByteCount(json) <= budget);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            Assert.AreEqual(total, root.GetProperty("count").GetInt32());
            Assert.AreEqual(offset, root.GetProperty("candidateOffset").GetInt32());
            var pageSize = root.GetProperty("candidates").GetArrayLength();
            Assert.IsTrue(pageSize > 0);
            Assert.AreEqual(
                root.GetProperty("hasMore").GetBoolean(),
                root.GetProperty("note").GetString()!.Contains("nextCandidateOffset", StringComparison.Ordinal));
            foreach (var candidate in root.GetProperty("candidates").EnumerateArray())
            {
                Assert.IsTrue(seenHandles.Add(candidate.GetProperty("symbolHandle").GetString()!));
            }

            pageCount++;
            if (!root.GetProperty("hasMore").GetBoolean())
            {
                Assert.AreEqual(JsonValueKind.Null, root.GetProperty("nextCandidateOffset").ValueKind);
                break;
            }

            var next = root.GetProperty("nextCandidateOffset").GetInt32();
            Assert.AreEqual(offset + pageSize, next);
            offset = next;
            Assert.IsTrue(pageCount <= total, "Continuation must always make progress.");
        } while (true);

        Assert.AreEqual(total, seenHandles.Count);
        Assert.IsTrue(pageCount > 1, "The byte ceiling must split the candidate list across pages.");
    }

    [TestMethod]
    public void Page_CompleteSetKeepsTheReleasedCountAndNote()
    {
        var candidates = new List<JsonObject>
        {
            new() { ["label"] = "A", ["symbolHandle"] = "a", ["kind"] = "Method" },
            new() { ["label"] = "B", ["symbolHandle"] = "b", ["kind"] = "Method" },
        };

        using var document = JsonDocument.Parse(new DisambiguationResponsePager().Page("Sample.Type.Member", candidates, 0));
        var root = document.RootElement;
        Assert.AreEqual(2, root.GetProperty("count").GetInt32());
        Assert.AreEqual(2, root.GetProperty("candidates").GetArrayLength());
        Assert.IsFalse(root.GetProperty("hasMore").GetBoolean());
        Assert.AreEqual(
            "Metadata name resolved to multiple symbols. Re-call this tool with the chosen 'symbolHandle'.",
            root.GetProperty("note").GetString());
    }

    [TestMethod]
    public void Page_OversizedFirstCandidateRefusesWithoutReturningANonAdvancingPage()
    {
        var candidates = new List<JsonObject>
        {
            new()
            {
                ["label"] = new string('x', 40_000),
                ["symbolHandle"] = "h",
                ["kind"] = "Method",
            },
        };

        var error = Assert.ThrowsExactly<PublicArgumentException>(() =>
            new DisambiguationResponsePager().Page("Sample.Type.Member", candidates, 0));
        StringAssert.Contains(error.Message, DisambiguationResponsePager.EnvironmentVariableName);
        StringAssert.Contains(error.Message, "candidateOffset");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("invalid")]
    [DataRow("0")]
    [DataRow("1023")]
    public void FromEnvironment_InvalidOrMissingValueUsesDefault(string? value) =>
        Assert.AreSame(DisambiguationResponsePager.Default, DisambiguationResponsePager.FromEnvironment(value));
}