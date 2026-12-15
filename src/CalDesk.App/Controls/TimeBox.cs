using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using CalDesk.Core;

namespace CalDesk.App.Controls;

/// <summary>
/// A fixed-width 24h time field (design 2026-12-01, P1): the control owns its text, which is always
/// the five-character mask <c>HH:mm</c> with <c>-</c> for missing digits, and exposes only a
/// <see cref="TimeOnly"/>. Digits fill the hour then the minute, Tab moves between the two, the
/// arrow keys step the segment under the caret and the wheel does the same while focused. Typing the
/// fourth digit raises <see cref="Completed"/>; the value is padded on focus loss or Enter.
/// </summary>
public class TimeBox : TextBox
{
    /// <summary>The committed time; null while any digit is still missing. Two-way by default.</summary>
    public static readonly StyledProperty<TimeOnly?> ValueProperty =
        AvaloniaProperty.Register<TimeBox, TimeOnly?>(
            nameof(Value), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Hours added by one ↑/↓ (×<see cref="ShiftMultiplier"/> with Shift).</summary>
    public static readonly StyledProperty<int> HourStepProperty =
        AvaloniaProperty.Register<TimeBox, int>(nameof(HourStep), 1);

    /// <summary>Minutes added by one ↑/↓ (×<see cref="ShiftMultiplier"/> with Shift).</summary>
    public static readonly StyledProperty<int> MinuteStepProperty =
        AvaloniaProperty.Register<TimeBox, int>(nameof(MinuteStep), 5);

    /// <summary>Multiplier applied to both steps while Shift is held.</summary>
    public static readonly StyledProperty<int> ShiftMultiplierProperty =
        AvaloniaProperty.Register<TimeBox, int>(nameof(ShiftMultiplier), 2);

    /// <summary>Whether stepping past the end of a segment wraps around (23→00, 55→00).</summary>
    public static readonly StyledProperty<bool> WrapOnStepProperty =
        AvaloniaProperty.Register<TimeBox, bool>(nameof(WrapOnStep), true);

    /// <summary>Whether a partial value is completed with zeros when the box loses focus.</summary>
    public static readonly StyledProperty<bool> PadOnLostFocusProperty =
        AvaloniaProperty.Register<TimeBox, bool>(nameof(PadOnLostFocus), true);

    /// <summary>Raised when typing the fourth digit turns an incomplete value into a complete one.
    /// Stepping, pasting, clearing or losing focus do not raise it.</summary>
    public static readonly RoutedEvent<RoutedEventArgs> CompletedEvent =
        RoutedEvent.Register<TimeBox, RoutedEventArgs>(nameof(Completed), RoutingStrategies.Bubble);

    private TimeInputState _state = TimeInputState.Blank;
    private TextPresenter? _presenter;
    private bool _syncing;

    static TimeBox()
    {
        // A single-line mask; the text is always written by the control itself.
        AcceptsReturnProperty.OverrideDefaultValue<TimeBox>(false);
        AcceptsTabProperty.OverrideDefaultValue<TimeBox>(false);
        IsUndoEnabledProperty.OverrideDefaultValue<TimeBox>(false);
        MaxLengthProperty.OverrideDefaultValue<TimeBox>(5);
    }

    public TimeBox()
    {
        // Digits line up between the two boxes (design R15). Set here rather than in the theme
        // because FontFeatureCollection has no XAML type converter.
        TextElement.SetFontFeatures(this, FontFeatureCollection.Parse("tnum"));

        // The Fluent clear button keeps showing next to any non-empty text and eats most of the
        // 64px box (the mask scrolled to ":00" in the snapshot), so the mask gets the full width.
        SetValue(InnerRightContentProperty, null);
    }

    public TimeOnly? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public int HourStep
    {
        get => GetValue(HourStepProperty);
        set => SetValue(HourStepProperty, value);
    }

    public int MinuteStep
    {
        get => GetValue(MinuteStepProperty);
        set => SetValue(MinuteStepProperty, value);
    }

    public int ShiftMultiplier
    {
        get => GetValue(ShiftMultiplierProperty);
        set => SetValue(ShiftMultiplierProperty, value);
    }

    public bool WrapOnStep
    {
        get => GetValue(WrapOnStepProperty);
        set => SetValue(WrapOnStepProperty, value);
    }

    public bool PadOnLostFocus
    {
        get => GetValue(PadOnLostFocusProperty);
        set => SetValue(PadOnLostFocusProperty, value);
    }

    /// <summary>Completes a partial value with zeros, or clears it when every slot is empty.</summary>
    public new void Clear() => Commit(TimeInputState.Blank);

    /// <summary>Parses <paramref name="text"/> with the shared rules (<c>930</c>, <c>09:30</c>,
    /// <c>9:30</c>…) and adopts it. Returns false and leaves the box untouched otherwise.</summary>
    public bool PasteText(string? text)
    {
        if (!TimeText.TryParse(text, out var time))
            return false;

        Commit(TimeInputState.FromValue(time));
        return true;
    }

    /// <summary>Replaces the contents with the clipboard text when it parses as a time.</summary>
    public async Task PasteFromClipboardAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        try
        {
            if (await clipboard.TryGetTextAsync() is { } text)
                PasteText(text);
        }
        catch (Exception)
        {
            // Remote/OS clipboard failures are not input errors; keep the mask as it was.
        }
    }

    /// <summary>Fires after the fourth digit completes a value (not for steps or pastes).</summary>
    public event EventHandler<RoutedEventArgs>? Completed
    {
        add => AddHandler(CompletedEvent, value);
        remove => RemoveHandler(CompletedEvent, value);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
        Render();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (_syncing)
            return;

        // A binding or the application writes Value: the whole value (or a blank) replaces the mask.
        if (change.Property == ValueProperty)
        {
            _state = Value is { } value ? TimeInputState.FromValue(value) : TimeInputState.Blank;
            Render();
        }
        // Text must never be written behind the state machine's back (context menu paste, TextBox
        // internals, a stray style setter): put the mask back.
        else if (change.Property == TextProperty && (string?)change.NewValue != _state.MaskText)
        {
            Render();
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);

        // Typing starts at the hour, and no text stays selected although a Tab entry selects all.
        _state = _state.WithCaret(0);
        Render();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        if (PadOnLostFocus)
            Commit(_state.Pad());

        base.OnLostFocus(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        // Never let the base class insert the raw characters.
        e.Handled = true;

        // A composition is in progress (IME): ignore its text until it commits or is cancelled.
        if (!string.IsNullOrEmpty(_presenter?.PreeditText) || string.IsNullOrEmpty(e.Text))
            return;

        foreach (var character in e.Text)
        {
            if (!TryDigit(character, out var digit))
                continue;

            var next = _state.TypeDigit(digit);
            if (next != _state)
                Commit(next, typedDigit: true);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!string.IsNullOrEmpty(_presenter?.PreeditText))
            return;

        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (e.Key)
        {
            case Key.Back:
                Commit(control ? TimeInputState.Blank : _state.Backspace());
                e.Handled = true;
                return;

            case Key.Delete:
                Commit(control ? TimeInputState.Blank : _state.Delete());
                e.Handled = true;
                return;

            case Key.Left:
                MoveCaret(-1);
                e.Handled = true;
                return;

            case Key.Right:
                MoveCaret(1);
                e.Handled = true;
                return;

            case Key.Home:
                _state = _state.WithCaret(0);
                Render();
                e.Handled = true;
                return;

            case Key.End:
                _state = _state.WithCaret(4);
                Render();
                e.Handled = true;
                return;

            case Key.Tab:
                var (next, stay) = _state.Tab(!shift);
                if (stay)
                {
                    Commit(next);
                    e.Handled = true;
                }

                // Not handled on the way out: focus navigation gets the key.
                return;

            case Key.Up:
                Step(1, shift);
                e.Handled = true;
                return;

            case Key.Down:
                Step(-1, shift);
                e.Handled = true;
                return;

            case Key.Enter:
                // Complete before the window's default button saves; Enter itself still saves.
                Commit(_state.Pad());
                return;

            case Key.Space:
                e.Handled = true;
                return;

            case Key.V when control:
                _ = PasteFromClipboardAsync();
                e.Handled = true;
                return;

            case Key.C when control:
                _ = CopyToClipboardAsync();
                e.Handled = true;
                return;

            default:
                base.OnKeyDown(e);
                return;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (!IsFocused || e.Delta.Y == 0)
        {
            base.OnPointerWheelChanged(e);
            return;
        }

        Step(e.Delta.Y > 0 ? 1 : -1, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (_presenter is null)
            return;

        // P1 simplification: the caret lands at the start of the nearest segment instead of at the
        // exact character. The colon (index 2) belongs to the hour.
        var position = _presenter.TextLayout.HitTestPoint(e.GetPosition(_presenter)).CharacterHit;
        var character = position.FirstCharacterIndex + position.TrailingLength;
        _state = _state.WithCaret(character >= 3 ? 2 : 0);
        Render();
    }

    private void Step(int direction, bool shift)
    {
        var multiplier = shift ? Math.Max(1, ShiftMultiplier) : 1;
        Commit(_state.Step(
            direction,
            Math.Max(0, HourStep) * multiplier,
            Math.Max(0, MinuteStep) * multiplier,
            WrapOnStep));
    }

    private void MoveCaret(int delta)
    {
        if (_state.MoveCaret(delta) is { } moved)
        {
            _state = moved;
            Render();
        }
    }

    /// <summary>Adopts a new state, publishes Value and the mask, and reports a typed completion.</summary>
    private void Commit(TimeInputState next, bool typedDigit = false)
    {
        _state = next;

        _syncing = true;
        try
        {
            SetCurrentValue(ValueProperty, _state.Value);
        }
        finally
        {
            _syncing = false;
        }

        Render();

        // "The fourth digit" is the one that leaves the caret after the last slot. A prefilled value
        // (the quick-add start at the next half hour) can already be complete after two keys; firing
        // there would steal the remaining minute digits for the end box. Re-typing the same last
        // digit still fires, which is what a user does when the mask already shows their time.
        if (typedDigit && _state.Value is not null && _state.Caret == 4)
            RaiseEvent(new RoutedEventArgs(CompletedEvent));
    }

    /// <summary>Writes the mask and the caret; also the self-healing path for a foreign Text write.</summary>
    private void Render()
    {
        _syncing = true;
        try
        {
            SetCurrentValue(TextProperty, _state.MaskText);
            var caret = _state.MaskCaretIndex;
            SetCurrentValue(CaretIndexProperty, caret);
            SetCurrentValue(SelectionStartProperty, caret);
            SetCurrentValue(SelectionEndProperty, caret);
        }
        finally
        {
            _syncing = false;
        }

        PseudoClasses.Set(":empty", _state.IsEmpty);
        PseudoClasses.Set(":incomplete", !_state.IsEmpty && _state.Value is null);
    }

    private async Task CopyToClipboardAsync()
    {
        if (_state.Value is not { } value || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        try
        {
            await clipboard.SetTextAsync(TimeText.Format(value));
        }
        catch (Exception)
        {
            // Nothing to report: copy is a convenience, the box keeps its value.
        }
    }

    private static bool TryDigit(char character, out int digit)
    {
        if (character is >= '0' and <= '9')
        {
            digit = character - '0';
            return true;
        }

        // Full-width digits (U+FF10–U+FF19) are the common IME output; accept them as digits.
        if (character is >= '０' and <= '９')
        {
            digit = character - '０';
            return true;
        }

        digit = 0;
        return false;
    }
}
