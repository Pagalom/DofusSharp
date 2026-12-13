using BestCrush.Network.Protocol;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class Protocol3848EffectsTest
{
    private static byte[] Effect(ulong code, long? value = null) => Message(
        Unsigned(10, code), Unsigned(13, code),
        value is { } number ? Unsigned(5, unchecked((ulong)number)) : []);
    private static byte[] Item => Message(Unsigned(3, 1), Unsigned(4, 42), Unsigned(5, 88), Bytes(7, Effect(118, 10)));

    [Fact]
    public void UnsupportedIngressEffectIsNotAnIntegerZero()
    {
        var result = Assert.Single(LiveForgemagingProtocol.ReadEffects([Effect(118)])!);
        Assert.Null(result.Value);
        var legacy = Assert.Single(LiveForgemagingProtocol.ReadEffects([Unsigned(10, 118)])!);
        Assert.Equal(0, legacy.Value);
        Assert.Equal(0, Assert.Single(LiveForgemagingProtocol.ReadEffects([Effect(118, 0)])!).Value);
    }

    [Fact]
    public void SharedCraftSuccessCannotBecomeForgemagingWithoutExplicitPoolStatus()
    {
        var description = Bytes(4, Item);
        Assert.Null(LiveForgemagingProtocol.Result(Message(Unsigned(1, 2), Unsigned(13, 2), Bytes(2, description))));
        Assert.NotNull(LiveForgemagingProtocol.Result(Message(Unsigned(1, 2), Bytes(2, description))));
        var result = LiveForgemagingProtocol.Result(Message(Unsigned(1, 2), Unsigned(13, 2),
            Bytes(2, Message(Unsigned(3, 0), description))));
        Assert.NotNull(result);
        Assert.Equal(0, result.PoolStatus);
        Assert.Equal(0, result.Sink);
    }

    [Fact]
    public void MismatchedResultProvenanceIsRejected()
    {
        Assert.Null(LiveForgemagingProtocol.Result(Message(Unsigned(1, 2), Unsigned(13, 1),
            Bytes(2, Message(Unsigned(3, 0), Bytes(4, Item))))));
    }

    private static byte[] Soul(bool badMarker = false) => JzsMarket(7010, 327,
        Message(JzsOffer(7010, 88, 327, 100, 1000, 10000, 100000),
            Bytes(5, Message(Unsigned(10, 4057), Unsigned(13, badMarker ? 4058UL : 4057UL),
                Bytes(9, Message(Unsigned(2, 123), Unsigned(4, 0))))),
            Bytes(5, Message(Unsigned(10, 4058), Unsigned(13, 4058),
                Bytes(9, Message(Unsigned(1, 5), Unsigned(4, 456))))),
            Bytes(5, Effect(70, 1))));

    [Fact]
    public void SoulIdentityKeepsStrictTwoParameterEffectsAfterIngressMarker()
    {
        var offer = Assert.Single(Assert.IsType<SoulMarketObservation>(SoulMarketDecoder.Decode(Soul())).Offers);
        Assert.Equal(456, offer.BossId);
        Assert.Equal(123, offer.GroupId);
        Assert.Equal(88, offer.OfferId);
        Assert.Null(SoulMarketDecoder.Decode(Soul(badMarker: true)));
    }

    [Fact]
    public void PetLevelAndExperienceRemainStructuredDiceValues()
    {
        var pet = PetMarketDecoder.Read([
            Message(Unsigned(10, 2821), Unsigned(13, 2821), Bytes(9, Message(Unsigned(1, 18), Unsigned(4, 27)))),
            Message(Unsigned(10, 2819), Unsigned(13, 2819), Bytes(9, Unsigned(4, 12345)))], 18);
        Assert.NotNull(pet);
        Assert.Equal(27, pet.Level);
        Assert.Equal(12345, pet.Experience);
    }
}
