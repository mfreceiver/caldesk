using CalDesk.Core;
using Xunit;

namespace CalDesk.Tests;

/// <summary>
/// Table-driven coverage of the masked time input state behind the TimeBox control (design
/// report 2026-12-01 §5.1; the first data row of each theory is that table's row number, so a
/// failure names it). A state is written as its mask (<c>14:3-</c>) plus the caret slot, a value
/// as <c>HH:mm</c> or null.
/// </summary>
public sealed class TimeInputStateTests
{
    private static TimeInputState S(string mask, int caret) =>
        new(mask.Replace('-', TimeInputState.Empty).Replace(":", string.Empty), caret);

    private static string? Text(TimeInputState s) => s.Value is { } v ? TimeText.Format(v) : null;

    private static TimeInputState Type(TimeInputState s, string digits)
    {
        foreach (var c in digits)
        {
            s = s.TypeDigit(c - '0');
        }

        return s;
    }

    private static TimeInputState Back(TimeInputState s, int count)
    {
        for (var i = 0; i < count; i++)
        {
            s = s.Backspace();
        }

        return s;
    }

    private static string Describe(TimeInputState s) => $"\"{s.MaskText}\" caret {s.Caret} value {Text(s) ?? "null"}";

    private static void AssertState(TimeInputState s, string mask, int caret, string? value) => AssertState(0, s, mask, caret, value);

    private static void AssertState(int row, TimeInputState s, string mask, int caret, string? value)
    {
        var expected = $"\"{mask}\" caret {caret} value {value ?? "null"}";
        Assert.True(Describe(s) == expected, $"design table row {row}: expected {expected}, got {Describe(s)}");
    }

    // ── typing (rows 1–11, 15–18) ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, "--:--", 0, "1", "1-:--", 1, null)]
    [InlineData(2, "--:--", 0, "14", "14:--", 2, null)]
    [InlineData(3, "--:--", 0, "143", "14:3-", 3, null)]
    [InlineData(4, "--:--", 0, "1430", "14:30", 4, "14:30")]
    [InlineData(5, "--:--", 0, "9", "09:--", 2, null)]          // 3–9 as a first key: leading zero, on to the minutes
    [InlineData(6, "--:--", 0, "930", "09:30", 4, "09:30")]     // the three-key "930" flow
    [InlineData(7, "--:--", 0, "24", "2-:--", 1, null)]         // nothing above 3 after a 2
    [InlineData(8, "--:--", 0, "2359", "23:59", 4, "23:59")]
    [InlineData(9, "--:--", 0, "0000", "00:00", 4, "00:00")]
    [InlineData(10, "--:--", 0, "146", "14:--", 2, null)]       // minute tens 6–9 ignored (D7)
    [InlineData(11, "--:--", 0, "12345", "12:34", 4, "12:34")]  // full: extra digits ignored
    [InlineData(15, "14:30", 0, "1", "1-:30", 1, null)]         // retyping the hour clears its ones digit (D1)
    [InlineData(16, "14:30", 0, "15", "15:30", 2, "15:30")]     // only the hour changed
    [InlineData(17, "15:30", 2, "45", "15:45", 4, "15:45")]     // only the minutes changed
    [InlineData(18, "14:30", 4, "5", "14:30", 4, "14:30")]      // full: ignored (D8)
    public void Typing_FollowsTheDigitRules(int row, string start, int caret, string digits, string mask, int expectedCaret, string? value)
    {
        AssertState(row, Type(S(start, caret), digits), mask, expectedCaret, value);
    }

    [Theory]
    [InlineData("9", "09:--", 2)]
    [InlineData("3", "03:--", 2)]
    [InlineData("23", "23:--", 2)]
    [InlineData("2", "2-:--", 1)]
    [InlineData("0", "0-:--", 1)]
    [InlineData("1", "1-:--", 1)]
    public void Typing_AFirstDigit_GetsItsLeadingZeroOnlyFromThreeUp(string digits, string mask, int caret)
    {
        var s = Type(TimeInputState.Blank, digits);
        AssertState(s, mask, caret, null);
        Assert.False(s.IsEmpty);
    }

    [Fact]
    public void Typing_ADigitOutOfRangeOrIntoAFullMask_ChangesNothing()
    {
        var full = TimeInputState.FromValue(new TimeOnly(14, 30));
        Assert.Equal(full, full.TypeDigit(0));
        Assert.Equal(S("19:30", 2), full.WithCaret(1).TypeDigit(9));
        Assert.Equal(full, full.WithCaret(4).TypeDigit(9));
        Assert.Equal(TimeInputState.Blank, TimeInputState.Blank.TypeDigit(-1));
        Assert.Equal(TimeInputState.Blank, TimeInputState.Blank.TypeDigit(10));
    }

    // ── backspace (rows 12–14) ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(12, "--:--", 0, "1234", 3, "1-:--", 1, null)]    // one digit at a time
    [InlineData(13, "--:--", 0, "1234", 5, "--:--", 0, null)]    // emptied; a further backspace changes nothing
    [InlineData(14, "14:30", 4, "", 1, "14:3-", 3, null)]        // a complete value loses its last digit too (D15)
    [InlineData(14, "14:30", 0, "", 1, "14:30", 0, "14:30")]     // nothing before the caret: ignored
    [InlineData(14, "14:--", 2, "", 1, "1-:--", 1, null)]
    [InlineData(14, "09:--", 2, "", 1, "0-:--", 1, null)]
    [InlineData(14, "1-3-", 4, "", 1, "1-:--", 2, null)]         // the nearest filled slot, skipping an empty one
    [InlineData(14, "1-:--", 4, "", 1, "--:--", 0, null)]
    public void Backspace_RemovesTheNearestDigitBeforeTheCaret(int row, string start, int caret, string digits, int count, string mask, int expectedCaret, string? value)
    {
        AssertState(row, Back(Type(S(start, caret), digits), count), mask, expectedCaret, value);
    }

    [Fact]
    public void Backspace_RetiresTheKeysInReverseOrder()
    {
        var s = Type(TimeInputState.Blank, "1234");
        AssertState(s.Backspace(), "12:3-", 3, null);
        AssertState(s.Backspace().Backspace(), "12:--", 2, null);
        AssertState(s.Backspace().Backspace().Backspace(), "1-:--", 1, null);
        AssertState(s.Backspace().Backspace().Backspace().Backspace(), "--:--", 0, null);
    }

    // ── delete (row 33) ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(33, "14:30", 0, "--:30", 0, null)]               // clears the hour segment
    [InlineData(33, "14:30", 1, "--:30", 0, null)]
    [InlineData(33, "14:30", 2, "14:--", 2, null)]
    [InlineData(33, "14:30", 4, "14:--", 2, null)]
    [InlineData(33, "--:--", 3, "--:--", 2, null)]
    [InlineData(33, "1-3-", 0, "--:3-", 0, null)]
    public void Delete_ClearsTheCaretSegment(int row, string start, int caret, string mask, int expectedCaret, string? value)
    {
        AssertState(row, S(start, caret).Delete(), mask, expectedCaret, value);
    }

    // ── ↑ / ↓ (rows 19–25, 39) ───────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(19, "14:30", 4, 1, 1, 5, true, "14:35", 4, "14:35")]   // minute step 5
    [InlineData(20, "14:30", 4, 1, 2, 10, true, "14:40", 4, "14:40")]  // Shift: ×2 = 10
    [InlineData(21, "14:30", 0, 1, 1, 5, true, "15:30", 0, "15:30")]   // hour step 1, caret kept
    [InlineData(22, "23:30", 0, 1, 1, 5, true, "00:30", 0, "00:30")]   // wraps (D9)
    [InlineData(23, "14:57", 4, 1, 1, 5, true, "14:02", 4, "14:02")]   // the minute wraps without carrying
    [InlineData(24, "14:--", 2, 1, 1, 5, true, "14:05", 2, "14:05")]   // padded before the step
    [InlineData(25, "--:--", 0, 1, 1, 5, true, "01:00", 0, "01:00")]   // empty starts from 00:00
    [InlineData(39, "--:--", 4, -1, 1, 5, true, "00:55", 4, "00:55")]  // empty, down: the minute wraps to 55
    [InlineData(39, "--:--", 0, -1, 1, 5, true, "23:00", 0, "23:00")]  // empty, down: the hour wraps to 23
    [InlineData(19, "14:30", 4, -1, 1, 5, true, "14:25", 4, "14:25")]
    [InlineData(22, "00:30", 0, -1, 1, 5, false, "00:30", 0, "00:30")]    // no wrap: clamped
    [InlineData(23, "14:58", 4, 1, 1, 5, false, "14:59", 4, "14:59")]      // no wrap: clamped at 59
    [InlineData(22, "23:30", 0, 1, 1, 5, false, "23:30", 0, "23:30")]      // no wrap: clamped at 23
    [InlineData(24, "1-:--", 1, 1, 1, 5, true, "02:00", 1, "02:00")]      // a lone hour digit pads to 01 first
    [InlineData(24, "14:3-", 3, 1, 1, 5, true, "14:35", 3, "14:35")]
    public void Step_ChangesTheCaretSegmentOnly(int row, string start, int caret, int direction, int hourStep, int minuteStep, bool wrap, string mask, int expectedCaret, string? value)
    {
        AssertState(row, S(start, caret).Step(direction, hourStep, minuteStep, wrap), mask, expectedCaret, value);
    }

    // ── Tab / Shift+Tab (rows 26–28) ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(26, "1-:--", 1, true, "01:--", 2, null, true)]            // the hour is padded, the Tab is swallowed
    [InlineData(27, "14:30", 2, true, "14:30", 2, "14:30", false)]        // out of the minutes: the Tab moves the focus
    [InlineData(28, "14:30", 2, false, "14:30", 0, "14:30", true)]        // Shift+Tab back into the hour
    [InlineData(26, "14:--", 0, true, "14:--", 2, null, true)]
    [InlineData(26, "14:30", 1, true, "14:30", 2, "14:30", true)]
    [InlineData(27, "14:3-", 3, true, "14:30", 3, "14:30", false)]        // the minutes are padded on the way out
    [InlineData(27, "14:--", 2, true, "14:--", 2, null, false)]           // an empty segment stays empty
    [InlineData(26, "--:--", 0, true, "--:--", 2, null, true)]
    [InlineData(28, "--:--", 2, false, "--:--", 0, null, true)]
    [InlineData(28, "14:3-", 3, false, "14:30", 0, "14:30", true)]
    [InlineData(28, "14:30", 0, false, "14:30", 0, "14:30", false)]       // out of the hour backwards: the focus moves
    public void Tab_MovesBetweenTheSegments_OrLeavesTheControl(int row, string start, int caret, bool forward, string mask, int expectedCaret, string? value, bool stay)
    {
        var (next, stayInControl) = S(start, caret).Tab(forward);
        Assert.True(stay == stayInControl, $"design table row {row}: StayInControl {stayInControl}, expected {stay}");
        AssertState(row, next, mask, expectedCaret, value);
    }

    // ── pad (rows 29–32) ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(29, "14:3-", "14:30", 4, "14:30")]           // a minute digit keeps its slot
    [InlineData(30, "1-:--", "01:00", 4, "01:00")]           // a lone hour digit is the ones digit
    [InlineData(31, "--:--", "--:--", 0, null)]              // empty stays empty
    [InlineData(32, "--3-", "00:30", 4, "00:30")]            // the hour pads to 00, the minute digit keeps its slot
    [InlineData(29, "14:--", "14:00", 4, "14:00")]
    [InlineData(29, "14:30", "14:30", 4, "14:30")]
    [InlineData(30, "2-:--", "02:00", 4, "02:00")]
    [InlineData(30, "1-3-", "01:30", 4, "01:30")]
    [InlineData(29, "--:3-", "00:30", 4, "00:30")]
    [InlineData(29, "1-:30", "01:30", 4, "01:30")]
    public void Pad_CompletesAHalfEnteredValue(int row, string start, string mask, int expectedCaret, string? value)
    {
        var s = S(start, 2).Pad();
        AssertState(row, s, mask, expectedCaret, value);
        Assert.Equal(s, s.Pad()); // idempotent
    }

    // ── ← / → (row 34) ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void LeftRight_MoveBetweenTheSegments_AndStopAtTheEdges()
    {
        var s = S("14:30", 4);
        AssertState(s.MoveCaret(-1)!.Value, "14:30", 0, "14:30");  // row 34
        Assert.Null(s.MoveCaret(-1)!.Value.MoveCaret(-1));         // at the hour edge: nowhere to go
        AssertState(s.MoveCaret(-1)!.Value.MoveCaret(1)!.Value, "14:30", 2, "14:30");
        Assert.Null(s.MoveCaret(1));
        Assert.Null(S("14:30", 2).MoveCaret(1));                   // already in the minute: no third segment
        Assert.Null(S("14:--", 1).MoveCaret(-1));
        AssertState(S("14:--", 1).MoveCaret(1)!.Value, "14:--", 2, null);
    }

    // ── pasted text (rows 35–37) ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(35, "930", "09:30")]
    [InlineData(36, "09:30", "09:30")]
    [InlineData(36, "9:30", "09:30")]
    [InlineData(36, " 9 ", "09:00")]
    [InlineData(36, "9", "09:00")]
    [InlineData(36, "09", "09:00")]
    [InlineData(36, "23", "23:00")]
    [InlineData(36, " 14:30 ", "14:30")]
    [InlineData(36, "0000", "00:00")]
    [InlineData(36, "2359", "23:59")]
    public void FromText_AcceptsWhatTimeTextAccepts_AndEndsPastTheValue(int row, string text, string value)
    {
        var state = TimeInputState.FromText(text);
        Assert.True(state.HasValue, $"design table row {row}: \"{text}\" was rejected");
        AssertState(row, state.GetValueOrDefault(), value, 4, value);
        Assert.False(state.GetValueOrDefault().IsEmpty);
    }

    [Theory]
    [InlineData(37, "9:3")]
    [InlineData(37, "09:5")]
    [InlineData(37, "09:30:00")]
    [InlineData(37, "9:30 AM")]
    [InlineData(37, "24:00")]
    [InlineData(37, "abc")]
    [InlineData(37, "")]
    [InlineData(37, "   ")]
    [InlineData(37, null)]
    public void FromText_RejectsTheRest(int row, string? text)
    {
        Assert.True(TimeInputState.FromText(text) is null, $"design table row {row}: \"{text}\" was accepted");
    }

    // ── construction and invariants (row 38) ──────────────────────────────────────────────────────

    [Fact]
    public void BlankAndFromValue_RoundTrip()
    {
        var blank = TimeInputState.Blank;
        AssertState(blank, "--:--", 0, null);
        Assert.True(blank.IsEmpty);
        Assert.Equal(TimeField.Hour, blank.Field);
        Assert.Equal(0, blank.MaskCaretIndex);

        var v = TimeInputState.FromValue(new TimeOnly(9, 5));
        AssertState(v, "09:05", 4, "09:05");
        Assert.False(v.IsEmpty);
        Assert.Equal(TimeField.Minute, v.Field);
        Assert.Equal(5, v.MaskCaretIndex);
        Assert.Equal(v, TimeInputState.FromText("09:05"));
    }

    [Fact]
    public void WithCaret_IsClampedToTheSlots()
    {
        Assert.Equal(0, TimeInputState.Blank.WithCaret(-3).Caret);
        Assert.Equal(4, TimeInputState.Blank.WithCaret(9).Caret);
        Assert.Equal(2, TimeInputState.Blank.WithCaret(2).Caret);
    }

    /// <summary>Row 38, over every state the digit rules can reach and every complete time: the
    /// mask never changes width, the caret never lands on the colon, a value exists exactly when
    /// no slot is empty, and padding completes every state that has a digit.</summary>
    [Fact]
    public void MaskText_IsAlwaysFiveCharacters_AndTheCaretNeverSitsOnTheColon()
    {
        var states = StatesReachedByTyping().Concat(
            from h in Enumerable.Range(0, 24)
            from m in Enumerable.Range(0, 60)
            select TimeInputState.FromValue(new TimeOnly(h, m)));

        Assert.All(states, s =>
        {
            Assert.Equal(5, s.MaskText.Length);
            Assert.InRange(s.MaskCaretIndex, 0, 5);
            Assert.NotEqual(2, s.MaskCaretIndex);
            Assert.Equal(s.IsEmpty, s.MaskText == "--:--");
            Assert.Equal(s.Value is null, s.MaskText.Contains('-'));
            if (s.Value is { } v)
            {
                Assert.Equal(s.MaskText, TimeText.Format(v));
            }
            else if (!s.IsEmpty)
            {
                Assert.True(s.Pad().Value.HasValue);
            }
        });
    }

    private static IEnumerable<TimeInputState> StatesReachedByTyping()
    {
        yield return TimeInputState.Blank;

        var level = new List<TimeInputState> { TimeInputState.Blank };
        for (var depth = 0; depth < 4; depth++)
        {
            var next = new List<TimeInputState>();
            foreach (var s in level)
            {
                foreach (var d in Enumerable.Range(0, 10))
                {
                    next.Add(s.TypeDigit(d));
                }
            }

            foreach (var t in next.Distinct())
            {
                yield return t;
            }

            level = next;
        }
    }
}
