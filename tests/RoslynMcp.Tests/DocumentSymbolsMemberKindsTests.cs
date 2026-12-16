using System.Text.Json;
using RoslynMcp.Core.Models;
using RoslynMcp.Host.Stdio.Tools;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class DocumentSymbolsMemberKindsTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task DocumentSymbols_NestedMembers_PreserveOutlineAndLocators()
    {
        const string source = """
            namespace Outline;
            public enum Top { A }
            public delegate void Callback();
            public class Owner
            {
                public string First = "",
                    Second = "";
                public event Callback? Started,
                    Stopped;
                public event Callback Changed { add { } remove { } }
                public Owner() { }
                ~Owner() { }
                public int Value => 1;
                public int this[int i] =>
                    i;
                public static Owner operator +(Owner a, Owner b) => a;
                public static Owner operator checked +(Owner a, Owner b) => a;
                public static implicit operator int(Owner x) => x.Value;
                public static explicit operator long(Owner x) => x.Value;
                public static explicit operator checked long(Owner x) => x.Value;
                public readonly record struct Inner
                {
                    public enum State
                    {
                        Ready,
                        Done
                    }
                    public delegate void Handler();
                }
                public void Run() { }
            }
            """;

        using var scope = CreateIsolatedSampleLibrarySolutionCopy();
        var path = scope.GetPath("SampleLib", "Outline.cs");
        await File.WriteAllTextAsync(path, source);
        await scope.LoadAsync(CancellationToken.None);

        const string metadataName = "Outline.Owner";
        var server = await GetPathAuthorizedServerAsync();
        using var info = JsonDocument.Parse(await SymbolTools.GetSymbolInfo(
            WorkspaceExecutionGate, SymbolSearchService, scope.WorkspaceId, metadataName: metadataName));
        var handle = info.RootElement.GetProperty("symbolHandle").GetString();
        Assert.IsNotNull(handle);

        DocumentSymbolDto[] expected =
        [
            new("Top", "Enum", ["public"], 2, 2, [new("A", "EnumMember", null, 2, 2, null)]),
            new("Callback", "Delegate", ["public"], 3, 3, null),
            new("Owner", "Class", ["public"], 4, 31,
            [
                new("First", "Field", ["public"], 6, 7, null),
                new("Second", "Field", ["public"], 6, 7, null),
                new("Started", "Event", ["public"], 8, 9, null),
                new("Stopped", "Event", ["public"], 8, 9, null),
                new("Changed", "Event", ["public"], 10, 10, null),
                new("Owner", "Constructor", ["public"], 11, 11, null),
                new("~Owner", "Destructor", [], 12, 12, null),
                new("Value", "Property", ["public"], 13, 13, null),
                new("this", "Indexer", ["public"], 14, 15, null),
                new("operator +", "Operator", ["public", "static"], 16, 16, null),
                new("operator checked +", "Operator", ["public", "static"], 17, 17, null),
                new("implicit operator int", "ConversionOperator", ["public", "static"], 18, 18, null),
                new("explicit operator long", "ConversionOperator", ["public", "static"], 19, 19, null),
                new("explicit operator checked long", "ConversionOperator", ["public", "static"], 20, 20, null),
                new("Inner", "RecordStruct", ["public", "readonly"], 21, 29,
                [
                    new("State", "Enum", ["public"], 23, 27,
                    [
                        new("Ready", "EnumMember", null, 25, 25, null),
                        new("Done", "EnumMember", null, 26, 26, null)
                    ]),
                    new("Handler", "Delegate", ["public"], 28, 28, null)
                ]),
                new("Run", "Method", ["public"], 30, 30, null)
            ])
        ];
        var expectedSymbols = JsonSerializer.SerializeToElement(expected, JsonSerializerOptions.Web);

        foreach (var json in new[]
        {
            await SymbolTools.GetDocumentSymbols(server, WorkspaceExecutionGate, SymbolSearchService, scope.WorkspaceId, filePath: path),
            await SymbolTools.GetDocumentSymbols(server, WorkspaceExecutionGate, SymbolSearchService, scope.WorkspaceId, metadataName: metadataName),
            await SymbolTools.GetDocumentSymbols(server, WorkspaceExecutionGate, SymbolSearchService, scope.WorkspaceId, symbolHandle: handle)
        })
        {
            using var response = JsonDocument.Parse(json);
            Assert.AreEqual(expected.Length, response.RootElement.GetProperty("count").GetInt32());
            Assert.IsTrue(JsonElement.DeepEquals(expectedSymbols, response.RootElement.GetProperty("symbols")), json);
        }
    }
}
