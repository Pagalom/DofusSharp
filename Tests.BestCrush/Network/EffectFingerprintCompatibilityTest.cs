using System.Security.Cryptography;
using System.Text;
using BestCrush.Network.Protocol;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class EffectFingerprintCompatibilityTest
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 20, 0, 0, TimeSpan.Zero);
    // Ordering observed in the real legacy soul-market fixtures: variant first,
    // action10 last; dice fields retain their original ordering too.
    private static byte[] Level => Message(Bytes(9, Message(Unsigned(1, 18), Unsigned(4, 80))), Unsigned(10, 2821));
    private static byte[] Experience => Message(Bytes(9, Message(Unsigned(2, 12975), Unsigned(4, 12345))), Unsigned(10, 2819));
    private static byte[] IntegerPower => Message(Unsigned(5, 3), Unsigned(10, 2862));
    private static byte[] Mark(byte[] effect, ulong code) => Message(effect, Unsigned(13, code));
    private static byte[][] LegacyEffects => [Level, Experience, IntegerPower];
    private static byte[][] CurrentEffects => [Mark(Level, 2821), Mark(Experience, 2819), Mark(IntegerPower, 2862)];

    private static byte[] Sale(params byte[][] effects) => Bytes(1, Message(Unsigned(1, 100),
        Bytes(3, Encoding.UTF8.GetBytes(Now.AddMinutes(-1).ToString("O"))), Bytes(5,
            Message(Unsigned(2, 100), Unsigned(3, 1), Message(effects.Select(effect => Bytes(1, effect)).ToArray())))));

    [Fact]
    public void IntegerPetPowerKeepsTheExactLegacyVariantAfterIngressProvenance()
    {
        var oldPet = Assert.IsType<PetItemReading>(PetMarketDecoder.Read(LegacyEffects, 18));
        var newPet = Assert.IsType<PetItemReading>(PetMarketDecoder.Read(CurrentEffects, 18));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(IntegerPower)), oldPet.Variant);
        Assert.Equal(oldPet.Variant, newPet.Variant);
        Assert.Equal(oldPet.Level, newPet.Level);
        Assert.Equal(oldPet.Experience, newPet.Experience);
        Assert.Equal(oldPet.Legendary, newPet.Legendary);
    }

    [Fact]
    public void DiceAndCodeOnlyPowersKeepTheirExistingFingerprints()
    {
        var dice = Message(Bytes(9, Message(Unsigned(1, 5), Unsigned(4, 42))), Unsigned(10, 1175));
        var codeOnly = Unsigned(10, 2864);
        var oldPet = Assert.IsType<PetItemReading>(PetMarketDecoder.Read([Level, dice, codeOnly], 18));
        var newPet = Assert.IsType<PetItemReading>(PetMarketDecoder.Read([
            Mark(Level, 2821), Mark(dice, 1175), Mark(codeOnly, 2864)], 18));
        var expected = new[] { dice, codeOnly }.Select(effect => Convert.ToHexString(SHA256.HashData(effect))).Order();
        Assert.Equal(string.Join('.', expected), oldPet.Variant);
        Assert.Equal(oldPet.Variant, newPet.Variant);
    }

    [Fact]
    public void RemovingAMarkerDoesNotSortFieldsOrRewriteOpaqueBytes()
    {
        // Legacy readers hashed raw wire order. Preserve this even for an
        // unusual but valid ordering; do not silently change existing IDs.
        var unusual = Message(Unsigned(10, 2862), Bytes(6, [0x80, 0x01]), Unsigned(5, 7));
        var marked = Message(Unsigned(10, 2862), Unsigned(13, 2862), Bytes(6, [0x80, 0x01]), Unsigned(5, 7));
        var oldPet = Assert.IsType<PetItemReading>(PetMarketDecoder.Read([Level, unusual], 18));
        var newPet = Assert.IsType<PetItemReading>(PetMarketDecoder.Read([Level, marked], 18));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(unusual)), oldPet.Variant);
        Assert.Equal(oldPet.Variant, newPet.Variant);
    }

    [Fact]
    public void PersonalHistoryIdentityIsUnchangedWhenOnlyIngressProvenanceIsAdded()
    {
        var legacy = Assert.Single(PersonalMarketHistoryDecoder.Decode(Sale(LegacyEffects), Now)!);
        var current = Assert.Single(PersonalMarketHistoryDecoder.Decode(Sale(CurrentEffects), Now)!);
        Assert.Equal(legacy.Id, current.Id);
        Assert.Equal(legacy.ItemId, current.ItemId);
        Assert.Equal(legacy.Quantity, current.Quantity);
        Assert.Equal(legacy.Price, current.Price);
    }

    [Fact]
    public void RecapturingAnOldSaleCannotConsumeAnotherIdenticalUnSoldListing()
    {
        string path = Path.Combine(Path.GetTempPath(), "effect-history-" + Guid.NewGuid() + ".db");
        try
        {
            var repository = new GlobalSalesRepository(path);
            string variant = Convert.ToHexString(SHA256.HashData(IntegerPower));
            var evidence = new ProductionListingEvidence("fixture", 100, 42, 80, variant, null);
            repository.SaveListing("server", new(1, 100, 1, 100, []), Now.AddHours(-2), evidence);
            repository.SaveListing("server", new(2, 100, 1, 100, []), Now.AddHours(-1), evidence with { InstanceUid = 43 });
            var legacy = PersonalMarketHistoryDecoder.Decode(Sale(LegacyEffects), Now)!;
            Assert.Equal(1, repository.MatchProductionHistory("server", "fixture", legacy, Now));
            var current = PersonalMarketHistoryDecoder.Decode(Sale(CurrentEffects), Now)!;
            Assert.Equal(0, repository.MatchProductionHistory("server", "fixture", current, Now));
            Assert.Single(repository.ReadProductionSales("server", "fixture", Now));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("mismatched")]
    [InlineData("duplicate")]
    [InlineData("non-varint")]
    public void InvalidProvenanceIsNeverSilentlyErased(string kind)
    {
        var invalid = kind switch
        {
            "duplicate" => Message(IntegerPower, Unsigned(13, 2862), Unsigned(13, 2862)),
            "non-varint" => Message(IntegerPower, Bytes(13, [1])),
            _ => Message(IntegerPower, Unsigned(13, 2864))
        };
        Assert.Null(PetMarketDecoder.Read([Level, invalid], 18));
        Assert.Null(PersonalMarketHistoryDecoder.Decode(Sale(Level, invalid), Now));
    }
}
