using System.Text;
using BestCrush.Network.Protocol;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

// Synthetic 3.8.4.9 wire fixtures, independently written from the native
// breeding consumers. They exercise the shipped profile and both normalization
// stages before the existing business decoder; these are not captured identities.
public sealed class Dofus38BreedingProtocolTest
{
    private static readonly Guid First = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Second = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static ProtocolMap LoadMap() => ProtocolMap.Load(
        Path.Combine(AppContext.BaseDirectory, "NetworkFixtures", "protocol-map.json"));

    private static byte[] Normalize(string physicalKey, string expectedCanonical, byte[] raw)
    {
        var map = LoadMap();
        Assert.True(map.IngressAdapter.Enabled);
        Assert.Equal("3.8.4.9", map.IngressAdapter.ClientBuild);
        Assert.True(map.IngressAdapter.TryNormalize(physicalKey, raw, out var key, out var body));
        Assert.Equal(expectedCanonical, key);
        return map.NormalizeBody(key, body);
    }

    private static void AssertErrorBranchRejected(string physicalKey, byte[] raw) =>
        Assert.False(LoadMap().IngressAdapter.TryNormalize(physicalKey, raw, out _, out _));

    [Fact]
    public void PeriodicPaddockPreservesDistinctMountsTrainingAndGaugeSemantics()
    {
        var raw = Bytes(1, Enclosure(
            Mount(First, level: 96, experience: 160_000, serenity: -2_001, species: 37, male: true, sterile: true),
            Mount(Second, level: 12, experience: 7_600, serenity: 1_209, species: 18, male: false, sterile: false)));

        var reading = BreedingPaddockDecoder.Decode(Normalize("cpyi", "hrf", raw));

        Assert.NotNull(reading);
        Assert.Equal(6, reading.Gauges.Count);
        Assert.Equal(new[] { PaddockGauge.SerenityGain, PaddockGauge.Maturity },
            reading.Gauges.Where(gauge => gauge.Active).Select(gauge => gauge.Gauge));
        Assert.Equal(50_003, reading.Gauges.Single(gauge => gauge.Gauge == PaddockGauge.Maturity).Fuel);
        Assert.Equal(2, reading.Mounts.Count);
        var first = reading.Mounts.Single(mount => mount.Id == First);
        Assert.Equal(96, first.Level);
        Assert.Equal(160_000, first.Experience);
        Assert.Equal(-2_001, first.Serenity);
        Assert.Equal(37, first.SpeciesId);
        Assert.Equal(BreedingMountSex.Male, first.Sex);
        Assert.Equal(BreedingMountFertility.Sterile, first.Fertility);
        Assert.Equal(12_000, first.Love);
        Assert.Equal(20_000, first.Maturity);
        Assert.Equal(13_000, first.Endurance);
        var second = reading.Mounts.Single(mount => mount.Id == Second);
        Assert.Equal(12, second.Level);
        Assert.Equal(7_600, second.Experience);
        Assert.Equal(1_209, second.Serenity);
        Assert.Equal(18, second.SpeciesId);
        Assert.Equal(BreedingMountSex.Female, second.Sex);
        Assert.Equal(BreedingMountFertility.Fertile, second.Fertility);
    }

    [Fact]
    public void StableUsesItsNewSuccessBranchAndKeepsAnExplicitEmptyRoster()
    {
        var raw = Bytes(2, Message(
            Bytes(1, Mount(First, 96, 160_000, -300, 37, true, false)),
            Bytes(1, Mount(Second, 12, 7_600, 900, 18, false, false))));

        var mounts = BreedingPaddockDecoder.DecodeStable(Normalize("cqbu", "hqv", raw));

        Assert.NotNull(mounts);
        Assert.Equal(new[] { First, Second }, mounts.Select(mount => mount.Id));
        Assert.Equal(new[] { 96, 12 }, mounts.Select(mount => mount.Level));
        Assert.Empty(BreedingPaddockDecoder.DecodeStable(Normalize("cqbu", "hqv", Bytes(2, [])))!);
        AssertErrorBranchRejected("cqbu", Unsigned(1, 0));
    }

    [Fact]
    public void SelectedEnclosureRequestAndResponseKeepTheCorrectNumberAndBody()
    {
        Assert.Equal(3, BreedingPaddockDecoder.DecodeEnclosureRequest(
            Normalize("cqcw", "hot", Unsigned(2, 3))));
        Assert.Null(BreedingPaddockDecoder.DecodeEnclosureRequest(
            Normalize("cqcw", "hot", Unsigned(2, 7))));

        var raw = Bytes(1, Bytes(2, Enclosure(Mount(First, 96, 160_000, -300, 37, true, false))));
        var reading = BreedingPaddockDecoder.DecodeSelectedEnclosure(Normalize("cqci", "hpa", raw));

        Assert.NotNull(reading);
        Assert.Equal(6, reading.Gauges.Count);
        Assert.Equal(First, Assert.Single(reading.Mounts).Id);
        // An error branch cannot be mistaken for an empty successful enclosure.
        AssertErrorBranchRejected("cqci", Unsigned(3, 1));
    }

    [Fact]
    public void TransfersDistinguishSuccessfulIdsFromFailuresInBothDirections()
    {
        var results = Message(Bytes(1, Transfer(First, 0)), Bytes(1, Transfer(Second, 1)));

        Assert.Equal(First, Assert.Single(BreedingPaddockDecoder.DecodeStableTransfer(
            Normalize("cqdj", "hqy", results), intoStable: true)!));
        Assert.Equal(First, Assert.Single(BreedingPaddockDecoder.DecodeStableTransfer(
            Normalize("cpxu", "hqk", Bytes(2, results)), intoStable: false)!));
        AssertErrorBranchRejected("cpxu", Unsigned(1, 1));
    }

    [Fact]
    public void DuplicateMountIdsCannotBecomeAValidPaddockSnapshot()
    {
        var mount = Mount(First, 96, 160_000, -300, 37, true, false);

        Assert.Null(BreedingPaddockDecoder.Decode(Normalize("cpyi", "hrf",
            Bytes(1, Enclosure(mount, mount)))));
    }

    // hrq: f2 is the mount map, f3 contains fuel rows, f4 is packed active gauges.
    private static byte[] Enclosure(params byte[][] mounts) => Message(
        Bytes(4, Packed(1, 3)),
        Message(Enumerable.Range(0, 6).Select(kind => Bytes(3,
            Message(Unsigned(1, (ulong)kind), Unsigned(3, (ulong)(50_000 + kind))))).ToArray()),
        Message(mounts.Select(mount => Bytes(2, mount)).ToArray()));

    // Map entry key=f1, hsn=f2. hsn reordered species, level, XP and training.
    private static byte[] Mount(Guid id, ulong level, ulong experience, long serenity,
        ulong species, bool male, bool sterile) => Message(
        Id(id), Bytes(2, Message(
            Unsigned(1, level), male ? Unsigned(2, 1) : [],
            Unsigned(4, unchecked((ulong)serenity)), Unsigned(5, experience),
            Bytes(8, Unsigned(3, 12_000)), // omitted enum has the Love=0 wire default
            Bytes(8, Message(Unsigned(2, 1), Unsigned(3, 20_000))),
            Bytes(8, Message(Unsigned(2, 2), Unsigned(3, 13_000))),
            sterile ? Unsigned(9, 1) : [], Unsigned(11, species))));

    private static byte[] Transfer(Guid id, ulong status) => Message(Id(id), Unsigned(2, status));
    private static byte[] Id(Guid id) => Bytes(1, Encoding.UTF8.GetBytes(id.ToString("D")));
}
