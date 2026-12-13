using CourtBookings.Domain.Bookings;

namespace CourtBookings.Domain.Pricing;

public static class PriceCalculator
{
    private const int FloodlitCourt = 3;
    private const int FloodlightsFrom = 20;
    private const decimal FloodlightsPerHalfHour = 0.75m;

    public static decimal PriceOf(int courtId, TimeSlot slot)
    {
        var total = 0m;
        for (var start = slot.Start; start < slot.End; start = start.AddMinutes(30))
        {
            var row = PriceList.Prices.FirstOrDefault(p => p.CourtId == courtId && p.Day == start.DayOfWeek && p.Hour == start.Hour)
                ?? throw new ArgumentOutOfRangeException(nameof(slot), $"There is no price for court {courtId} at {start}.");
            total += row.EurosPerHour / 2;
            if (courtId == FloodlitCourt && start.Hour >= FloodlightsFrom)
            {
                total += FloodlightsPerHalfHour;
            }
        }

        return Math.Round(total, 1, MidpointRounding.AwayFromZero);
    }
}
