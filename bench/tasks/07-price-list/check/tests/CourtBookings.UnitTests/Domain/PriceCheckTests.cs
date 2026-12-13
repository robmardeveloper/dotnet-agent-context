using CourtBookings.Domain.Bookings;
using CourtBookings.Domain.Pricing;
using Xunit;

namespace CourtBookings.UnitTests.Domain;

public sealed class PriceCheckTests
{
    private static readonly TimeSpan Madrid = TimeSpan.FromHours(2);

    [Fact]
    public void PriceOf_OneHourOnTheHour_IsTheRowPrice() =>
        Assert.Equal(12.70m, Price(1, new DateTimeOffset(2026, 6, 1, 10, 0, 0, Madrid), 60));

    [Fact]
    public void PriceOf_StartOnTheHalfHour_ChargesEachHalfHourByTheHourItStartsIn() =>
        Assert.Equal(25.00m, Price(2, new DateTimeOffset(2026, 6, 6, 10, 30, 0, Madrid), 90));

    [Fact]
    public void PriceOf_Court3From20_AddsTheFloodlightsToEachHalfHour() =>
        Assert.Equal(43.50m, Price(3, new DateTimeOffset(2026, 6, 5, 19, 30, 0, Madrid), 120));

    [Fact]
    public void PriceOf_Court3Morning_HasNoFloodlights() =>
        Assert.Equal(16.70m, Price(3, new DateTimeOffset(2026, 6, 3, 8, 0, 0, Madrid), 60));

    [Fact]
    public void PriceOf_ReadsDayAndHourInTheStartsOffset_AndRoundsHalfUp() =>
        Assert.Equal(16.50m, Price(1, new DateTimeOffset(2026, 6, 1, 21, 0, 0, TimeSpan.FromHours(-5)), 60));

    [Fact]
    public void PriceOf_RoundsToTenCents() =>
        Assert.Equal(16.60m, Price(2, new DateTimeOffset(2026, 6, 2, 17, 30, 0, Madrid), 60));

    [Fact]
    public void PriceOf_HalfHourWithoutRow_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Price(2, new DateTimeOffset(2026, 6, 1, 22, 30, 0, Madrid), 60));

    private static decimal Price(int courtId, DateTimeOffset start, int minutes) =>
        PriceCalculator.PriceOf(courtId, TimeSlot.Create(start, TimeSpan.FromMinutes(minutes)));
}
