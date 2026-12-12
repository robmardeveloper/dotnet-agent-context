using CourtBookings.Domain.Bookings;
using Xunit;

namespace CourtBookings.UnitTests.Domain;

public sealed class OpeningHoursCheckTests
{
    [Theory]
    [InlineData(7, 30, 60, 0)]
    [InlineData(0, 0, 60, 0)]
    [InlineData(22, 30, 60, 0)]
    [InlineData(21, 30, 120, 0)]
    [InlineData(7, 0, 60, 2)]
    public void Create_OutsideOpeningHours_ThrowsOutsideOpeningHours(int hour, int minute, int minutes, int offsetHours)
    {
        var start = new DateTimeOffset(2026, 6, 1, hour, minute, 0, TimeSpan.FromHours(offsetHours));

        var exception = Assert.Throws<BookingRuleException>(() => TimeSlot.Create(start, TimeSpan.FromMinutes(minutes)));

        Assert.Equal(BookingError.OutsideOpeningHours, exception.Error);
    }

    [Theory]
    [InlineData(8, 0, 60, 0)]
    [InlineData(22, 0, 60, 0)]
    [InlineData(21, 0, 120, 0)]
    [InlineData(8, 0, 60, 2)]
    [InlineData(22, 0, 60, -5)]
    public void Create_InsideOpeningHours_CreatesTheSlot(int hour, int minute, int minutes, int offsetHours)
    {
        var start = new DateTimeOffset(2026, 6, 1, hour, minute, 0, TimeSpan.FromHours(offsetHours));

        var slot = TimeSlot.Create(start, TimeSpan.FromMinutes(minutes));

        Assert.Equal(start, slot.Start);
    }
}
