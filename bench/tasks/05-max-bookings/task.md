New rule: a user can have at most 3 upcoming bookings. An upcoming booking is a confirmed booking that has not started yet. Cancelled bookings and bookings that have already started do not count.

When a user who already has 3 upcoming bookings tries to book again, refuse it with a new booking error, TooManyBookings. The API answers it with 409 Conflict, and it needs a user text in English and in Spanish, like the other errors.

Keep the constructor of BookCourtHandler as it is. Every implementation of IBookingRepository, including the fakes in the tests, must keep working. Write tests for the new rule. When you are done, every test in the solution must pass.
