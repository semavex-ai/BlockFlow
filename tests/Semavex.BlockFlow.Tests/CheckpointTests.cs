using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Semavex.BlockFlow.Security;
using Semavex.BlockFlow.Serialization;

namespace Semavex.BlockFlow.Tests;

public sealed class CheckpointDocumentTests
{
    private static readonly byte[] ChainKey = RandomNumberGenerator.GetBytes(32);

    private static readonly DateTimeOffset CreatedAt = new DateTimeOffset(2026, 12, 9, 10, 11, 12, TimeSpan.Zero).AddTicks(3_456_780);

    private static Checkpoint NewCheckpoint() => new(
        CheckpointDocument.NewId(CreatedAt),
        "blockflow",
        CreatedAt,
        [
            new CheckpointEntry("order", 7, RandomNumberGenerator.GetBytes(32)),
            new CheckpointEntry("payment", 42, RandomNumberGenerator.GetBytes(32)),
        ]);

    [Fact]
    public void Ids_sort_by_creation_time_and_are_safe_as_names()
    {
        var id = CheckpointDocument.NewId(CreatedAt);

        Assert.Matches(@"^20261209T101112\.345678Z-[0-9a-f]{8}$", id);
        Assert.True(CheckpointDocument.IsValidId(id));
        Assert.True(string.CompareOrdinal(id, CheckpointDocument.NewId(CreatedAt.AddSeconds(1))) < 0);
        Assert.NotEqual(id, CheckpointDocument.NewId(CreatedAt));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData(".hidden")]
    public void Unsafe_ids_are_rejected(string? id) => Assert.False(CheckpointDocument.IsValidId(id));

    [Fact]
    public void A_serialized_checkpoint_parses_back_and_is_authentic()
    {
        var checkpoint = NewCheckpoint();

        var parsed = CheckpointDocument.Parse(CheckpointDocument.Serialize(checkpoint, ChainKey));

        Assert.Equal((checkpoint.Id, checkpoint.Schema, checkpoint.CreatedAt), (parsed.Checkpoint.Id, parsed.Checkpoint.Schema, parsed.Checkpoint.CreatedAt));
        Assert.Equal(
            checkpoint.Entries.Select(entry => (entry.Table, entry.Sequence, Convert.ToHexString(entry.ChainValue.Span))),
            parsed.Checkpoint.Entries.Select(entry => (entry.Table, entry.Sequence, Convert.ToHexString(entry.ChainValue.Span))));
        Assert.True(CheckpointDocument.IsAuthentic(parsed, ChainKey));
    }

    [Fact]
    public void The_document_is_readable_json()
    {
        var json = JsonNode.Parse(CheckpointDocument.Serialize(NewCheckpoint(), ChainKey))!;

        Assert.Equal(CheckpointDocument.Format, (string?)json["format"]);
        Assert.Equal("2026-12-09T10:11:12.345678Z", (string?)json["createdAt"]);
        Assert.Equal(42, (long?)json["entries"]![1]!["sequence"]);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("schema")]
    [InlineData("createdAt")]
    [InlineData("table")]
    [InlineData("sequence")]
    [InlineData("chainValue")]
    public void Changing_any_field_makes_the_checkpoint_inauthentic(string field)
    {
        var json = JsonNode.Parse(CheckpointDocument.Serialize(NewCheckpoint(), ChainKey))!.AsObject();
        var entry = json["entries"]![1]!.AsObject();

        switch (field)
        {
            case "id": json["id"] = CheckpointDocument.NewId(CreatedAt); break;
            case "schema": json["schema"] = "other"; break;
            case "createdAt": json["createdAt"] = "2026-12-09T10:11:12.345679Z"; break;
            case "table": entry["table"] = "invoice"; break;
            case "sequence": entry["sequence"] = 43; break;
            case "chainValue": entry["chainValue"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); break;
        }

        var parsed = CheckpointDocument.Parse(Encoding.UTF8.GetBytes(json.ToJsonString()));

        Assert.False(CheckpointDocument.IsAuthentic(parsed, ChainKey));
    }

    [Fact]
    public void A_checkpoint_made_with_another_chain_key_is_inauthentic()
    {
        var parsed = CheckpointDocument.Parse(CheckpointDocument.Serialize(NewCheckpoint(), RandomNumberGenerator.GetBytes(32)));

        Assert.False(CheckpointDocument.IsAuthentic(parsed, ChainKey));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"format":"something/else"}""")]
    [InlineData("""{"format":"Semavex.BlockFlow/checkpoint/v1","id":"../x","schema":"s","createdAt":"2026-12-09T10:11:12.345678Z","entries":[],"mac":""}""")]
    [InlineData("""{"format":"Semavex.BlockFlow/checkpoint/v1","id":"a","schema":"s","createdAt":"yesterday","entries":[],"mac":""}""")]
    [InlineData("""{"format":"Semavex.BlockFlow/checkpoint/v1","id":"a","schema":"s","createdAt":"2026-12-09T10:11:12.345678Z","entries":[{"table":"t","sequence":0,"chainValue":"AAAA"}],"mac":""}""")]
    [InlineData("""{"format":"Semavex.BlockFlow/checkpoint/v1","id":"a","schema":"s","createdAt":"2026-12-09T10:11:12.345678Z","entries":{},"mac":""}""")]
    public void Malformed_documents_are_rejected(string document)
    {
        Assert.Throws<FormatException>(() => CheckpointDocument.Parse(Encoding.UTF8.GetBytes(document)));
    }
}

public sealed class JsonEquivalenceTests
{
    [Theory]
    [InlineData("""{"a":1,"b":"x"}""", """{"b":"x","a":1}""")]
    [InlineData("""{"a":1.50}""", """{"a":1.5}""")]
    [InlineData("""{"a":1e2}""", """{"a":100}""")]
    [InlineData("""{"a":[1,{"b":null}]}""", """{ "a" : [ 1 , { "b" : null } ] }""")]
    [InlineData("""{"a":1E+30}""", """{"a":1000000000000000000000000000000}""")] // too large for decimal
    public void Equivalent_json_is_equal(string left, string right)
    {
        Assert.True(JsonEquivalence.AreEquivalent(JsonNode.Parse(left), JsonNode.Parse(right)));
    }

    [Theory]
    [InlineData("""{"a":1}""", """{"a":2}""")]
    [InlineData("""{"a":1}""", """{"a":"1"}""")]
    [InlineData("""{"a":1}""", """{"a":1,"b":1}""")]
    [InlineData("""{"a":1}""", """{"b":1}""")]
    [InlineData("""{"a":[1,2]}""", """{"a":[2,1]}""")]
    [InlineData("""{"a":null}""", """{"a":false}""")]
    [InlineData("""{"a":true}""", """{"a":false}""")]
    [InlineData("""{"a":"x"}""", """{"a":"X"}""")]
    [InlineData("""{"a":{}}""", """{"a":[]}""")]
    public void Different_json_is_not_equal(string left, string right)
    {
        Assert.False(JsonEquivalence.AreEquivalent(JsonNode.Parse(left), JsonNode.Parse(right)));
    }
}

public sealed class FileSystemAnchorTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "blockflow-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Document = "{\"checkpoint\":1}"u8.ToArray();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private async Task<List<AnchoredDocument>> ReadAllAsync(string schema = "blockflow")
    {
        var documents = new List<AnchoredDocument>();
        await foreach (var document in new FileSystemAnchor(_directory).ReadAllAsync(schema, Ct))
        {
            documents.Add(document);
        }

        return documents;
    }

    [Fact]
    public async Task Published_checkpoints_are_read_back_in_order()
    {
        var anchor = new FileSystemAnchor(_directory);

        await anchor.PublishAsync("blockflow", "20261209T111112.345678Z-0a1b2c3d", Document, Ct);
        await anchor.PublishAsync("blockflow", "20261209T101112.345678Z-0a1b2c3d", Document, Ct);
        await anchor.PublishAsync("audit", "20261209T101112.345678Z-ffffffff", Document, Ct);

        var documents = await ReadAllAsync();
        Assert.Equal(["20261209T101112.345678Z-0a1b2c3d", "20261209T111112.345678Z-0a1b2c3d"], documents.Select(document => document.CheckpointId));
        Assert.All(documents, document => Assert.Equal(Document, document.Content.ToArray()));
        Assert.True(File.Exists(Path.Combine(_directory, "blockflow", "20261209T101112.345678Z-0a1b2c3d.json")));
    }

    [Fact]
    public async Task A_checkpoint_is_never_overwritten()
    {
        var anchor = new FileSystemAnchor(_directory);
        await anchor.PublishAsync("blockflow", "20261209T101112.345678Z-0a1b2c3d", Document, Ct);

        await Assert.ThrowsAsync<IOException>(() => anchor.PublishAsync("blockflow", "20261209T101112.345678Z-0a1b2c3d", "{}"u8.ToArray(), Ct));

        Assert.Equal(Document, (await ReadAllAsync()).Single().Content.ToArray());
    }

    [Fact]
    public async Task A_missing_directory_has_no_checkpoints()
    {
        Assert.Empty(await ReadAllAsync());
    }

    [Theory]
    [InlineData("blockflow", "../escape")]
    [InlineData("blockflow", "a\\b")]
    [InlineData("../blockflow", "20261209T101112.345678Z-0a1b2c3d")]
    [InlineData("Blockflow", "20261209T101112.345678Z-0a1b2c3d")]
    public async Task Names_that_could_escape_the_directory_are_rejected(string schema, string id)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => new FileSystemAnchor(_directory).PublishAsync(schema, id, Document, Ct));
    }
}
