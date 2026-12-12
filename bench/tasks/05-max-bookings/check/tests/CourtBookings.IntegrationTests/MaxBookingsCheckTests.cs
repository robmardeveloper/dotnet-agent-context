using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Resources;
using CourtBookings.Api.Bookings;
using Xunit;

namespace CourtBookings.IntegrationTests;

public sealed class MaxBookingsCheckTests : IAsyncDisposable
{
    private static readonly ResourceManager Texts = new("CourtBookings.Api.Resources.BookingErrors", typeof(Program).Assembly);

    private readonly CourtBookingsApiFactory factory = new();

    [Fact]
    public async Task PostBookings_FourthUpcomingBooking_Returns409()
    {
        var client = factory.CreateClientForAlice();
        foreach (var hours in new[] { 1, 3, 5 })
        {
            var booked = await client.PostAsJsonAsync("/bookings", new BookCourtRequest(1, CourtBookingsApiFactory.Now.AddHours(hours), 60), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        }

        var response = await client.PostAsJsonAsync("/bookings", new BookCourtRequest(1, CourtBookingsApiFactory.Now.AddHours(7), 60), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public void TooManyBookings_HasAnEnglishAndASpanishText()
    {
        var english = Texts.GetString("TooManyBookings", CultureInfo.InvariantCulture);
        var spanish = Texts.GetString("TooManyBookings", CultureInfo.GetCultureInfo("es"));

        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.False(string.IsNullOrWhiteSpace(spanish));
        Assert.NotEqual(english, spanish);
    }

    public ValueTask DisposeAsync() => factory.DisposeAsync();
}
