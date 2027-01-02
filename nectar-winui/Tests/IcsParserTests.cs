using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class IcsParserTests
{
    [Fact]
    public void UnfoldsRfc5545LinesAndUnescapesSinglePass()
    {
        string ics = "BEGIN:VCALENDAR\r\n" +
                     "BEGIN:VEVENT\r\n" +
                     "SUMMARY:Design Review\\, Part\r\n" +
                     "  2\\\\Final\r\n" +
                     "DTSTART:20261222T150000Z\r\n" +
                     "DTEND:20261222T160000Z\r\n" +
                     "DESCRIPTION:Agenda:\\nItem 1\\; Item 2\r\n" +
                     "X-GOOGLE-CONFERENCE:https://meet.company.internal/room-42\r\n" +
                     "END:VEVENT\r\n" +
                     "END:VCALENDAR\r\n";

        var start = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddDays(7);
        var events = IcsParser.ParseIcsEvents(ics, start, end);

        Assert.Single(events);
        Assert.Equal("Design Review, Part 2\\Final", events[0].Summary);
        Assert.Equal("https://meet.company.internal/room-42", events[0].JoinUrl);
    }

    [Fact]
    public void SkipsCancelledEventsAndSupportsDurationProperty()
    {
        string ics = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            SUMMARY:Cancelled Sync
            STATUS:CANCELLED
            DTSTART:20261222T120000Z
            DTEND:20261222T130000Z
            END:VEVENT
            BEGIN:VEVENT
            SUMMARY:Standup
            DTSTART:20261222T140000Z
            DURATION:PT30M
            LOCATION:https://zoom.us/j/1234567890.
            END:VEVENT
            END:VCALENDAR
            """;

        var start = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddDays(7);
        var events = IcsParser.ParseIcsEvents(ics, start, end);

        Assert.Single(events);
        Assert.Equal("Standup", events[0].Summary);
        Assert.Equal(TimeSpan.FromMinutes(30), events[0].EndLocal - events[0].StartLocal);
        Assert.Equal("https://zoom.us/j/1234567890", events[0].JoinUrl);
    }

    [Fact]
    public void FastForwardsOldDailyAndWeeklyRrulesPast500Days()
    {
        string ics = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            SUMMARY:Legacy Daily Standup
            DTSTART:20230101T150000Z
            DTEND:20230101T151500Z
            RRULE:FREQ=DAILY;INTERVAL=1
            END:VEVENT
            BEGIN:VEVENT
            SUMMARY:Legacy Weekly Sync
            DTSTART:20200106T160000Z
            DTEND:20200106T170000Z
            RRULE:FREQ=WEEKLY;BYDAY=MO,WE
            END:VEVENT
            END:VCALENDAR
            """;

        var start = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddDays(7);
        var events = IcsParser.ParseIcsEvents(ics, start, end);

        Assert.True(events.Count(e => e.Summary == "Legacy Daily Standup") >= 7);
        Assert.True(events.Count(e => e.Summary == "Legacy Weekly Sync") >= 2);
    }

    [Fact]
    public void ParsesAllDayEventAndDateOnlyUntilInclusively()
    {
        string ics = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            SUMMARY:Holiday Break
            DTSTART;VALUE=DATE:20261222
            RRULE:FREQ=DAILY;UNTIL=20261224
            END:VEVENT
            END:VCALENDAR
            """;

        var start = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 21)));
        var end = start.AddDays(10);
        var events = IcsParser.ParseIcsEvents(ics, start, end);

        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.True(e.IsAllDay));
    }

    [Fact]
    public void UnescapeIcsHandlesEscapedBackslashBeforeDelimiter()
    {
        Assert.Equal(@"foo\,bar", IcsParser.UnescapeIcs(@"foo\\\,bar"));
        Assert.Equal(@"a\b,c;d e", IcsParser.UnescapeIcs(@"a\\b\,c\;d\ne"));
    }
}
