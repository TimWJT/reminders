using Reminders.Core;
using Xunit;

namespace Reminders.Tests;

public class WhenParserTests
{
    // Monday 16 Nov 2026, 10:00
    private static readonly DateTime Now = new(2026, 11, 16, 10, 0, 0);

    private static When P(string text, bool monthFirst = false) => WhenParser.Parse(text, Now, monthFirst);

    [Theory]
    [InlineData("fri 3pm", 2026, 11, 20, 15, 0)]
    [InlineData("friday at 3:30pm", 2026, 11, 20, 15, 30)]
    [InlineData("tomorrow 9am", 2026, 11, 17, 9, 0)]
    [InlineData("tomorrow morning", 2026, 11, 17, 9, 0)]
    [InlineData("tonight", 2026, 11, 16, 20, 0)]
    [InlineData("3pm", 2026, 11, 16, 15, 0)]
    [InlineData("9am", 2026, 11, 17, 9, 0)]          // already past today, so tomorrow
    [InlineData("at 5", 2026, 11, 16, 17, 0)]
    [InlineData("noon", 2026, 11, 16, 12, 0)]
    [InlineData("15:45", 2026, 11, 16, 15, 45)]
    [InlineData("5 dec 9:30am", 2026, 12, 5, 9, 30)]
    [InlineData("dec 5th at 2 pm", 2026, 12, 5, 14, 0)]
    [InlineData("next mon 8am", 2026, 11, 23, 8, 0)]
    [InlineData("mon 11am", 2026, 11, 16, 11, 0)]    // still ahead today
    [InlineData("mon 9am", 2026, 11, 23, 9, 0)]      // passed today, so next week
    [InlineData("in 2 hours", 2026, 11, 16, 12, 0)]
    [InlineData("in 30 mins", 2026, 11, 16, 10, 30)]
    [InlineData("in half an hour", 2026, 11, 16, 10, 30)]
    [InlineData("2026-12-05 15:00", 2026, 12, 5, 15, 0)]
    [InlineData("2026-12-05T07:05", 2026, 12, 5, 7, 5)]
    [InlineData("fri 20 nov 4pm", 2026, 11, 20, 16, 0)]
    [InlineData("12am tomorrow", 2026, 11, 17, 0, 0)]
    public void Timed(string text, int y, int mo, int d, int h, int mi)
    {
        var w = P(text);
        Assert.False(w.AllDay);
        Assert.Equal(new DateTime(y, mo, d, h, mi, 0), w.At);
    }

    [Theory]
    [InlineData("today", 2026, 11, 16)]
    [InlineData("tomorrow", 2026, 11, 17)]
    [InlineData("tmrw", 2026, 11, 17)]
    [InlineData("fri", 2026, 11, 20)]
    [InlineData("on Friday", 2026, 11, 20)]
    [InlineData("monday", 2026, 11, 23)]
    [InlineData("in 3 days", 2026, 11, 19)]
    [InlineData("in a week", 2026, 11, 23)]
    [InlineData("next week", 2026, 11, 23)]
    [InlineData("weekend", 2026, 11, 21)]
    [InlineData("end of week", 2026, 11, 20)]
    [InlineData("end of month", 2026, 11, 30)]
    [InlineData("5 dec", 2026, 12, 5)]
    [InlineData("december 25", 2026, 12, 25)]
    [InlineData("3 jan", 2027, 1, 3)]                // already past this year
    [InlineData("5/12", 2026, 12, 5)]                // day/month
    [InlineData("5/12/2027", 2027, 12, 5)]
    [InlineData("2026-12-05", 2026, 12, 5)]
    public void AllDay(string text, int y, int mo, int d)
    {
        var w = P(text);
        Assert.True(w.AllDay, text);
        Assert.Equal(new DateTime(y, mo, d), w.At);
    }

    [Fact]
    public void MonthFirstCultures()
    {
        Assert.Equal(new DateTime(2026, 12, 5), P("12/5", monthFirst: true).At);
    }

    [Theory]
    [InlineData("")]
    [InlineData("whenever")]
    [InlineData("31 feb")]
    [InlineData("25:00")]
    [InlineData("13pm")]
    [InlineData("3")]
    public void Rejects(string text)
    {
        Assert.False(WhenParser.TryParse(text, Now, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void DescribesInPlainWords()
    {
        Assert.Equal("Today, 3pm", P("3pm").Describe(Now));
        Assert.Equal("Tomorrow", P("tomorrow").Describe(Now));
        Assert.Equal("Fri 20 Nov, 3:30pm", P("fri 3:30pm").Describe(Now));
        Assert.Equal("Sun 3 Jan 2027", P("3 jan").Describe(Now));
    }
}
