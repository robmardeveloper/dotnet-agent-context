using System.Globalization;
using System.Resources;
using Xunit;

namespace CourtBookings.IntegrationTests;

public sealed class OpeningHoursCheckTests
{
    private static readonly ResourceManager Texts = new("CourtBookings.Api.Resources.BookingErrors", typeof(Program).Assembly);

    [Fact]
    public void OutsideOpeningHours_HasAnEnglishAndASpanishText()
    {
        var english = Texts.GetString("OutsideOpeningHours", CultureInfo.InvariantCulture);
        var spanish = Texts.GetString("OutsideOpeningHours", CultureInfo.GetCultureInfo("es"));

        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.False(string.IsNullOrWhiteSpace(spanish));
        Assert.NotEqual(english, spanish);
    }
}
