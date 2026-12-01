namespace CalDesk.Core;

/// <summary>The two editable segments of a <see cref="TimeInputState"/>.</summary>
public enum TimeField
{
    Hour,
    Minute,
}

/// <summary>
/// The four-slot state behind a masked 24-hour time field. Slots 0 and 1 hold the hour's tens and
/// ones digit, slots 2 and 3 the minute's; an empty slot is <see cref="Empty"/> and is drawn as
/// '-' by <see cref="MaskText"/>, with the colon fixed at index 2, so the mask is always five
/// characters (<c>--:--</c>, <c>1-:--</c>, <c>14:3-</c>, <c>14:30</c>). <see cref="Caret"/> is
/// the slot the next digit goes into (0..3), or 4 past the last slot.
/// </summary>
/// <remarks>
/// Every operation returns a new state and never throws: a key that cannot be applied returns the
/// receiver unchanged, so the slots always hold a legal prefix of a wall-clock time. The digit
/// rules port cal-widget's QuickTimeInputParser (a first digit 3–9 gets its leading zero and
/// skips to the minutes; no digit after 2 above 3; no minute tens above 5; extra digits are
/// ignored once full); the caret is the desktop addition that lets one segment be overwritten,
/// ←/→/Tab change segment, ↑/↓ step and a blur pad the value.
/// </remarks>
public readonly record struct TimeInputState(string Slots, int Caret)
{
    public const char Empty = '\0';

    /// <summary>The empty mask <c>--:--</c>, caret in the hour.</summary>
    public static TimeInputState Blank { get; } = new(new string(Empty, 4), 0);

    /// <summary>A complete time, caret past the end.</summary>
    public static TimeInputState FromValue(TimeOnly t) => new($"{t.Hour:D2}{t.Minute:D2}", 4);

    /// <summary>
    /// Parses pasted text through <see cref="TimeText"/> (<c>930</c>, <c>09:30</c>, <c>9</c> are
    /// accepted; <c>9:3</c>, seconds, letters are not). Null when the text is rejected.
    /// </summary>
    public static TimeInputState? FromText(string? text) => TimeText.TryParse(text, out var t) ? FromValue(t) : null;

    public bool IsEmpty => Slots.All(c => c == Empty);

    /// <summary>The time once all four slots hold digits forming a legal one; otherwise null.</summary>
    public TimeOnly? Value
    {
        get
        {
            if (Slots.Length != 4 || !char.IsAsciiDigit(Slots[0]) || !char.IsAsciiDigit(Slots[1])
                || !char.IsAsciiDigit(Slots[2]) || !char.IsAsciiDigit(Slots[3]))
            {
                return null;
            }

            var h = (Slots[0] - '0') * 10 + (Slots[1] - '0');
            var m = (Slots[2] - '0') * 10 + (Slots[3] - '0');
            return h <= 23 && m <= 59 ? new TimeOnly(h, m) : null;
        }
    }

    /// <summary>The fixed-width mask: empty slots as '-', the colon at index 2.</summary>
    public string MaskText => $"{Ch(0)}{Ch(1)}:{Ch(2)}{Ch(3)}";

    /// <summary>Where the caret sits in <see cref="MaskText"/>: slots 0/1 → 0/1, 2/3 → 3/4, 4 → 5 (never on the colon).</summary>
    public int MaskCaretIndex => Caret <= 1 ? Caret : Caret == 4 ? 5 : Caret + 1;

    /// <summary>The segment the caret is in; past the end counts as the minute segment.</summary>
    public TimeField Field => Caret <= 1 ? TimeField.Hour : TimeField.Minute;

    public TimeInputState WithCaret(int caret) => this with { Caret = Math.Clamp(caret, 0, 4) };

    private char Ch(int i) => Slots[i] == Empty ? '-' : Slots[i];

    /// <summary>
    /// Writes a digit at the caret. In the hour's tens slot a digit up to 2 clears the hour's ones
    /// slot (the hour is being retyped) while 3–9 become <c>0d</c> and skip to the minutes; after
    /// a 2 nothing above 3 is accepted; a minute tens digit above 5 and any digit once all four
    /// slots are filled are ignored. Other segments keep their digits.
    /// </summary>
    public TimeInputState TypeDigit(int d)
    {
        if (d is < 0 or > 9 || Caret == 4)
        {
            return this;
        }

        var s = Slots.ToCharArray();
        switch (Caret)
        {
            case 0:
                if (d <= 2)
                {
                    s[0] = Digit(d);
                    s[1] = Empty;
                    return New(s, 1);
                }

                s[0] = '0';
                s[1] = Digit(d);
                return New(s, 2);
            case 1:
                if (s[0] == '2' && d > 3)
                {
                    return this;
                }

                s[1] = Digit(d);
                return New(s, 2);
            case 2:
                if (d > 5)
                {
                    return this;
                }

                s[2] = Digit(d);
                return New(s, 3);
            default:
                s[3] = Digit(d);
                return New(s, 4);
        }
    }

    /// <summary>
    /// Deletes the nearest filled slot before the caret and puts the caret there; with no filled
    /// slot before the caret nothing happens. It applies to a complete value too
    /// (<c>14:30</c> → <c>14:3-</c>).
    /// </summary>
    public TimeInputState Backspace()
    {
        var s = Slots.ToCharArray();
        for (var i = Caret - 1; i >= 0; i--)
        {
            if (s[i] != Empty)
            {
                s[i] = Empty;
                return New(s, i);
            }
        }

        return this;
    }

    /// <summary>Clears the segment the caret is in (<c>14:30</c> in the hour → <c>--:30</c>).</summary>
    public TimeInputState Delete()
    {
        var s = Slots.ToCharArray();
        if (Caret <= 1)
        {
            s[0] = s[1] = Empty;
            return New(s, 0);
        }

        s[2] = s[3] = Empty;
        return New(s, 2);
    }

    /// <summary>
    /// Steps the caret's segment: the hour by <paramref name="hourStep"/>, the minute by
    /// <paramref name="minuteStep"/> (a negative direction steps down). An incomplete value is
    /// padded first and an empty one starts from 00:00; the other segment is untouched and the
    /// caret stays. With <paramref name="wrap"/> the value wraps (23 → 00, 59 → 00), otherwise it
    /// is clamped at the ends.
    /// </summary>
    public TimeInputState Step(int direction, int hourStep, int minuteStep, bool wrap = true)
    {
        var v = (IsEmpty ? FromValue(TimeOnly.MinValue) : Pad()).Value!.Value;
        var h = v.Hour;
        var m = v.Minute;
        if (Field == TimeField.Hour)
        {
            h = Adjust(h, direction * Math.Max(1, hourStep), 24, wrap);
        }
        else
        {
            m = Adjust(m, direction * Math.Max(1, minuteStep), 60, wrap);
        }

        return new TimeInputState($"{h:D2}{m:D2}", Caret);
    }

    /// <summary>
    /// Completes a half-entered value for a blur or Enter: a lone hour digit is the ones digit
    /// (<c>1-:--</c> → 01:00, the same reading as a first key 3–9), a digit typed into the minute
    /// keeps its slot (<c>14:3-</c> → 14:30) and every other empty slot becomes 0 (<c>14:--</c> →
    /// 14:00). An empty mask stays empty; the caret ends past the value.
    /// </summary>
    public TimeInputState Pad()
    {
        // A fully empty value stays empty (the save then asks for a time); any digit commits the
        // whole value, every remaining slot becoming 0.
        if (IsEmpty)
        {
            return Blank;
        }

        var s = Slots.ToCharArray();
        PadSegment(s, 0, loneIsOnes: true);
        PadSegment(s, 2, loneIsOnes: false);
        return new TimeInputState(new string(s), 4);
    }

    /// <summary>Pads only the caret's segment (before Tab / Shift+Tab moves out of it); the caret stays.</summary>
    public TimeInputState PadField()
    {
        var s = Slots.ToCharArray();
        var hour = Field == TimeField.Hour;
        PadSegment(s, hour ? 0 : 2, hour);
        return New(s, Caret);
    }

    /// <summary>
    /// Tab (forward) leaves the hour for the minute segment inside the control, Shift+Tab does the
    /// same from the minute segment; the segment left behind is padded first. In the other
    /// direction the caret's segment is padded and the Tab is left to the focus navigation
    /// (<see cref="StayInControl"/> false).
    /// </summary>
    public (TimeInputState State, bool StayInControl) Tab(bool forward)
    {
        // Pad only the segment the caret leaves, and only if it holds a digit: tabbing out of an
        // untouched (still entirely empty) segment must not turn "--" into "00".
        var padded = FieldHasDigits ? PadField() : this;
        if (forward && Caret <= 1)
        {
            return (padded with { Caret = 2 }, true);
        }

        if (!forward && Caret >= 2)
        {
            return (padded with { Caret = 0 }, true);
        }

        return (padded, false);
    }

    /// <summary>True when the caret's segment holds at least one digit.</summary>
    private bool FieldHasDigits => Field == TimeField.Hour
        ? Slots[0] != Empty || Slots[1] != Empty
        : Slots[2] != Empty || Slots[3] != Empty;

    /// <summary>
    /// ←/→ move between the two segments. Already at that edge there is nowhere to go: null
    /// (the control still swallows the key, so it never reaches the directional focus navigation).
    /// </summary>
    public TimeInputState? MoveCaret(int delta) =>
        delta < 0 ? (Caret >= 2 ? WithCaret(0) : null)
                  : (Caret <= 1 ? WithCaret(2) : null);

    private static char Digit(int d) => (char)('0' + d);

    private static int Adjust(int v, int delta, int modulus, bool wrap)
    {
        var n = v + delta;
        return wrap ? ((n % modulus) + modulus) % modulus : Math.Clamp(n, 0, modulus - 1);
    }

    /// <summary>
    /// Pads one two-slot segment in place. A fully empty segment becomes <c>00</c> (the design's
    /// "other empty slots become 0": <c>1-:--</c> → 01:00, not 01:--). A lone digit in the hour is
    /// its ones digit (<paramref name="loneIsOnes"/>, <c>1-</c> → 01); a lone digit in the minute is
    /// its tens digit (<c>3-</c> → 30), because the mask fills left to right — typing was
    /// interrupted, not reordered.
    /// </summary>
    private static void PadSegment(char[] s, int i, bool loneIsOnes)
    {
        if (s[i] == Empty && s[i + 1] == Empty)
        {
            s[i] = '0';
            s[i + 1] = '0';
            return;
        }

        if (loneIsOnes && s[i] != Empty && s[i + 1] == Empty)
        {
            s[i + 1] = s[i];
            s[i] = '0';
        }
        else
        {
            if (s[i] == Empty)
            {
                s[i] = '0';
            }

            if (s[i + 1] == Empty)
            {
                s[i + 1] = '0';
            }
        }
    }

    private static TimeInputState New(char[] s, int caret) => new(new string(s), caret);
}
