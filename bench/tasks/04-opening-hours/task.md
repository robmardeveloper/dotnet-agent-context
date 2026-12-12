New rule: the club is open from 08:00 to 23:00. A booking must start at 08:00 or later and end at 23:00 or earlier, both measured in the time zone offset of the booking's own start time.

Add a new booking error, OutsideOpeningHours, for bookings outside those hours. The API answers it with 400 Bad Request, and it needs a user text in English and in Spanish, like the other errors. Write unit tests for the new rule. When you are done, every test in the solution must pass.
