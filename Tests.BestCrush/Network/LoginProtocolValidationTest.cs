using System.Text.Json;
using BestCrush.Network.Protocol;

namespace Tests.BestCrush.Network;

// Explicit local replay only. Never copy a capture to the repository or print decoded values.
public sealed class LoginProtocolValidationTest
{
    private const string CaptureVariable = "BESTCRUSH_LOGIN_WIRE";

    private sealed class LocalCaptureFactAttribute : FactAttribute
    {
        public LocalCaptureFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CaptureVariable)))
                Skip = "Local login capture not supplied.";
        }
    }

    [LocalCaptureFact]
    public void FreshLoginMatchesRosterAndLoadsInventoryAndProfessions()
    {
        var adapter = ProtocolMap.Load(Path.Combine(AppContext.BaseDirectory, "NetworkFixtures", "protocol-map.json")).IngressAdapter;
        Assert.True(adapter.Enabled);
        var paths = Environment.GetEnvironmentVariable(CaptureVariable)!
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.NotEmpty(paths);
        foreach (var path in paths) CheckLogin(adapter, path);
    }

    // One fresh single-client login per file. wire.jsonl lacks TCP ownership and server selection.
    private static void CheckLogin(ProtocolIngressAdapter adapter, string path)
    {
        CharacterWireCandidateSnapshot? roster = null;
        bool matched = false, inventory = false, professions = false;
        foreach (var line in File.ReadLines(path))
        {
            using var json = JsonDocument.Parse(line);
            var row = json.RootElement;
            if (row.GetProperty("direction").GetString() != "S→C") continue;
            if (!adapter.TryNormalize(row.GetProperty("key").GetString()!,
                row.GetProperty("bodyBase64").GetBytesFromBase64(), out var key, out var body)) continue;
            switch (key)
            {
                case "ksc":
                    Assert.True(roster is null, "Another roster arrived before login completed.");
                    Assert.True(CharacterWireCandidateDecoder.TryDecode(key, body, out roster), "Invalid roster.");
                    break;
                case "ksb":
                    Assert.True(roster is not null && !matched, "Unexpected character selection.");
                    Assert.True(CharacterWireCandidateDecoder.TryDecode(key, body, out var selected)
                        && CharacterWireCandidateDecoder.HasMatchingCandidate(selected!, roster!), "Character mismatch.");
                    matched = true;
                    break;
                case "irl" when matched:
                    var stock = InventoryBankSnapshotDecoder.Decode(key, body);
                    inventory = stock?.Status is StockSnapshotCandidateStatus.CompleteCandidate
                        or StockSnapshotCandidateStatus.EmptyCandidate;
                    break;
                case "ipz" when matched:
                    professions |= ProfessionIpzDecoder.TryDecode(body, out var jobs) && jobs!.Rows.Count == 20;
                    break;
            }
            if (inventory && professions) return;
        }
        Assert.True(roster is not null, "Missing roster.");
        Assert.True(matched, "Missing character selection.");
        Assert.True(inventory, "Missing complete inventory.");
        Assert.True(professions, "Missing complete professions.");
    }
}
