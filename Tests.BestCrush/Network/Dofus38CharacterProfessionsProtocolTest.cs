using System.Text;
using BestCrush.Network.Protocol;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

// Synthetic 3.8.4.9 fixtures. These exercise the shipped ingress profile and
// existing strict ephemeral readers, without manufacturing account identity.
public sealed class Dofus38CharacterProfessionsProtocolTest
{
    private static ProtocolMap LoadMap() => ProtocolMap.Load(
        Path.Combine(AppContext.BaseDirectory, "NetworkFixtures", "protocol-map.json"));

    private static byte[] Canonical(string physical, string expected, byte[] raw)
    {
        var map = LoadMap();
        Assert.True(map.IngressAdapter.Enabled);
        Assert.Equal("3.8.4.9", map.IngressAdapter.ClientBuild);
        Assert.True(map.IngressAdapter.TryNormalize(physical, raw, out var key, out var body));
        Assert.Equal(expected, key);
        // Character and profession readers consume the live schema before the
        // separate legacy semantic normalizer used for economic observations.
        return body;
    }

    private static byte[] Character(ulong id, string name, ulong level, ulong breed) =>
        Message(Unsigned(4, id), Bytes(2, Message(Unsigned(1, level),
            Bytes(2, Encoding.UTF8.GetBytes(name)), Bytes(5, Message(
                Unsigned(3, 900_001), Unsigned(6, breed))))));

    [Fact]
    public void RosterAndSelectedCharacterKeepDistinctIdsNamesLevelsAndBreedCandidates()
    {
        var first = Character(41, "Fixture-Alpha", 196, 9);
        var second = Character(42, "Fixture-Beta", 101, 18);
        var rosterBody = Canonical("ctgj", "ksc", Message(Bytes(1, first), Bytes(1, second)));
        // The account scalar and unrelated second character in this success
        // envelope must not be interpreted as the active character.
        var selectedBody = Canonical("ctfu", "ksb", Bytes(1, Message(
            Unsigned(1, 900_002), Bytes(2, second), Bytes(4, first))));

        Assert.True(CharacterWireCandidateDecoder.TryDecode("ksc", rosterBody, out var roster));
        Assert.True(CharacterWireCandidateDecoder.TryDecode("ksb", selectedBody, out var selected));
        Assert.NotNull(roster);
        Assert.NotNull(selected);
        Assert.Equal(2, roster.Candidates.Count);
        var alpha = roster.Candidates.Single(person => person.CharacterIdCandidate == 41);
        Assert.Equal("Fixture-Alpha", alpha.Name);
        Assert.Equal(196, alpha.Level);
        Assert.Equal(9, alpha.ClassIdCandidate);
        var beta = Assert.Single(selected.Candidates);
        Assert.Equal(42UL, beta.CharacterIdCandidate);
        Assert.Equal("Fixture-Beta", beta.Name);
        Assert.Equal(101, beta.Level);
        Assert.Equal(18, beta.ClassIdCandidate);
        Assert.True(CharacterWireCandidateDecoder.HasMatchingCandidate(selected, roster));
        Assert.True(CharacterWireCandidateDecoder.CompareClassCandidates(selected, roster));
        Assert.False(selected.IdentityConfirmed);
        Assert.False(roster.IdentityConfirmed);
    }

    [Fact]
    public void ASelectionErrorBranchDoesNotCreateAnEphemeralCharacter()
    {
        var rawError = Bytes(2, Unsigned(1, 3));
        Assert.False(LoadMap().IngressAdapter.TryNormalize("ctfu", rawError, out _, out _));
    }

    private static byte[] Profession(ulong id, ulong level, ulong xp, ulong lower, ulong upper) =>
        Message(Unsigned(1, level), Unsigned(2, id), xp == 0 ? [] : Unsigned(3, xp),
            Unsigned(4, upper), Unsigned(5, 800_001), Unsigned(6, lower));

    [Fact]
    public void TwentyProfessionsPreserveTheJobIdLevelXpAndBothThresholds()
    {
        var rows = Enumerable.Range(0, 20).Select(index => Bytes(2, Profession(
            (ulong)(index + 1), index == 0 ? 1UL : (ulong)(100 + index),
            index == 0 ? 0UL : (ulong)(200_000 + 1_000 * index),
            (ulong)(100_000 + 1_000 * index), (ulong)(300_000 + 1_000 * index)))).ToArray();
        var body = Canonical("crbl", "ipz", Message(Unsigned(1, 2), Message(rows)));

        Assert.True(ProfessionIpzDecoder.TryDecode(body, out var snapshot));
        Assert.NotNull(snapshot);
        Assert.Equal(20, snapshot.Rows.Count);
        Assert.Equal(1, snapshot.ImplicitZeroExperienceRows);
        Assert.Equal(1, snapshot.Rows[0].Level);
        Assert.Equal(0UL, snapshot.Rows[0].ExperienceCounter);
        var eighteenth = snapshot.Rows[17];
        Assert.Equal(117, eighteenth.Level);
        Assert.Equal(217_000UL, eighteenth.ExperienceCounter);
        Assert.Equal(18UL, eighteenth.UnidentifiedVarints[5]);
        Assert.Equal(117_000UL, eighteenth.UnidentifiedVarints[3]);
        Assert.Equal(317_000UL, eighteenth.UnidentifiedVarints[6]);
        Assert.Equal(3, eighteenth.UnidentifiedVarints.Count);
    }

    [Fact]
    public void TheSameProfessionMessageCanCarryAnIsolatedProgressUpdate()
    {
        var body = Canonical("crbl", "ipz", Bytes(2,
            Profession(7, 44, 123_456, 120_000, 130_000)));
        Assert.True(ProfessionIpzDecoder.TryDecodeSingleRow(body, out var row));
        Assert.NotNull(row);
        Assert.Equal(44, row.Level);
        Assert.Equal(123_456UL, row.ExperienceCounter);
        Assert.Equal(7UL, row.UnidentifiedVarints[5]);
        Assert.False(ProfessionIpzDecoder.TryDecode(body, out _));
    }
}
