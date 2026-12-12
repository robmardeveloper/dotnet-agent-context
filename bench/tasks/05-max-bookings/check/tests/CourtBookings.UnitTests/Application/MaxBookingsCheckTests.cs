using CourtBookings.Application.Bookings;
using CourtBookings.Domain.Bookings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace CourtBookings.UnitTests.Application;

public sealed class MaxBookingsCheckTests
{
    private const int CourtId = 1;
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan OneHour = TimeSpan.FromMinutes(60);

    private readonly InMemoryBookingRepository bookings = new();
    private readonly FakeTimeProvider timeProvider = new(Now);
    private readonly BookCourtHandler handler;

    public MaxBookingsCheckTests() =>
        handler = new BookCourtHandler(
            new InMemoryCourtRepository(CourtId), bookings, new InMemoryEmailSender(), timeProvider, NullLogger<BookCourtHandler>.Instance);

    [Fact]
    public async Task HandleAsync_FourthUpcomingBooking_ThrowsTooManyBookings()
    {
        await BookThreeForAliceAsync();

        var exception = await Assert.ThrowsAsync<BookingRuleException>(() => BookAsync(TestUsers.Alice, 7));

        Assert.Equal(BookingError.TooManyBookings, exception.Error);
    }

    [Fact]
    public async Task HandleAsync_AnotherUser_IsNotLimitedByAlicesBookings()
    {
        await BookThreeForAliceAsync();

        await BookAsync(TestUsers.Bob, 7);

        Assert.Equal(4, bookings.Saved.Count);
    }

    [Fact]
    public async Task HandleAsync_OneOfThemCancelled_BooksAgain()
    {
        await BookThreeForAliceAsync();
        bookings.Saved[0].Cancel(timeProvider.GetUtcNow());

        await BookAsync(TestUsers.Alice, 7);

        Assert.Equal(4, bookings.Saved.Count);
    }

    [Fact]
    public async Task HandleAsync_OneOfThemAlreadyOver_BooksAgain()
    {
        await BookThreeForAliceAsync();
        timeProvider.Advance(TimeSpan.FromMinutes(150));

        await BookAsync(TestUsers.Alice, 7);

        Assert.Equal(4, bookings.Saved.Count);
    }

    private async Task BookThreeForAliceAsync()
    {
        await BookAsync(TestUsers.Alice, 1);
        await BookAsync(TestUsers.Alice, 3);
        await BookAsync(TestUsers.Alice, 5);
    }

    private Task<BookingConfirmation> BookAsync(CourtBookings.Domain.Users.UserId user, int hoursFromNow) =>
        handler.HandleAsync(
            new BookCourtCommand(user, TestUsers.AliceEmail, CourtId, Now.AddHours(hoursFromNow), OneHour),
            TestContext.Current.CancellationToken);
}
