using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using CalDesk.App.Controls;

namespace CalDesk.App.Tests;

/// <summary>The time box's keyboard contract (design 2026-12-01 §4.2, §4.7, §5.3): digits fill the
/// mask, Tab stays inside the hours then leaves, Backspace/Delete, ↑↓ and the focused wheel step the
/// segment, Enter and focus loss pad, typing the fourth digit raises Completed, and foreign values or
/// texts are repaired.</summary>
public sealed class TimeBoxTests
{
    private static (Window Window, Button Previous, TimeBox Box, Button Next) NewBox(bool padOnLostFocus = true)
    {
        var window = new Window { Width = 240, Height = 160 };
        var previous = new Button { Content = "before" };
        var box = new TimeBox { PadOnLostFocus = padOnLostFocus };
        var next = new Button { Content = "after" };
        box.Theme = Assert.IsType<ControlTheme>(window.FindResource("CardTimeBox"));
        window.Content = new StackPanel { Spacing = 4, Children = { previous, box, next } };
        window.Show();
        Assert.True(box.Focus());
        Dispatcher.UIThread.RunJobs();
        return (window, previous, box, next);
    }

    private static void Press(Window window, Key key, PhysicalKey physical,
        RawInputModifiers modifiers = RawInputModifiers.None, string? symbol = null) =>
        window.KeyPress(key, modifiers, physical, symbol);

    private static void Type(Window window, string digits)
    {
        foreach (var digit in digits)
            window.KeyTextInput(digit.ToString());
    }

    private static void Wheel(Window window, Control control, double delta)
    {
        var centre = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        window.MouseWheel(centre.Value, new Vector(0, delta));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void TypingFourDigits_FillsTheMask_RaisesCompletedAndMovesTheCaretToTheEnd()
    {
        var (window, _, box, _) = NewBox();
        var completed = 0;
        box.Completed += (_, _) => completed++;
        try
        {
            Type(window, "1430");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("14:30", box.Text);
            Assert.Equal(new TimeOnly(14, 30), box.Value);
            Assert.Equal(5, box.CaretIndex);
            Assert.Equal(1, completed);
            Assert.DoesNotContain(":incomplete", box.Classes);
            Assert.DoesNotContain(":empty", box.Classes);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TypingOverAPrefilledValue_RaisesCompletedOnlyForTheLastSlot()
    {
        var (window, _, box, next) = NewBox();
        var completed = 0;
        box.Completed += (_, _) => completed++;
        try
        {
            next.Focus();
            Dispatcher.UIThread.RunJobs();
            box.Value = new TimeOnly(10, 30);
            Assert.True(box.Focus());
            Dispatcher.UIThread.RunJobs();

            // The prefilled minutes survive an hour overwrite: 1,4 already read 14:30, but the
            // window must not jump to the end box before the user's minute digits arrive.
            Type(window, "14");
            Assert.Equal("14:30", box.Text);
            Assert.Equal(new TimeOnly(14, 30), box.Value);
            Assert.Equal(0, completed);
            Assert.True(box.IsFocused);

            Type(window, "30");
            Assert.Equal("14:30", box.Text);
            Assert.Equal(1, completed);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Backspace_RemovesDigits_AndClearsTheValueWhenTheHoursBreak()
    {
        var (window, _, box, _) = NewBox();
        try
        {
            Type(window, "1430");
            Press(window, Key.Back, PhysicalKey.Backspace);
            Assert.Equal("14:3-", box.Text);
            Assert.Null(box.Value);
            Assert.Equal(4, box.CaretIndex);

            Press(window, Key.Back, PhysicalKey.Backspace);
            Assert.Equal("14:--", box.Text);
            Assert.Null(box.Value);
            Assert.Equal(3, box.CaretIndex);

            Press(window, Key.Back, PhysicalKey.Backspace);
            Assert.Equal("1-:--", box.Text);
            Assert.Equal(1, box.CaretIndex);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Delete_ClearsTheSegmentUnderTheCaret_AndCtrlBackspaceClearsEverything()
    {
        var (window, _, box, _) = NewBox();
        try
        {
            Type(window, "1430");
            Press(window, Key.Home, PhysicalKey.Home);
            Press(window, Key.Delete, PhysicalKey.Delete);
            Assert.Equal("--:30", box.Text);
            Assert.Null(box.Value);
            Assert.Equal(0, box.CaretIndex);

            Type(window, "08");
            Press(window, Key.Back, PhysicalKey.Backspace, RawInputModifiers.Control);
            Assert.Equal("--:--", box.Text);
            Assert.Null(box.Value);
            Assert.Contains(":empty", box.Classes);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Tab_PadsTheHours_StaysInside_ThenHandsFocusOn()
    {
        var (window, _, box, next) = NewBox();
        try
        {
            Type(window, "1");
            Assert.Equal("1-:--", box.Text);

            Press(window, Key.Tab, PhysicalKey.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.True(box.IsFocused);
            Assert.Equal("01:--", box.Text);
            Assert.Equal(3, box.CaretIndex);
            Assert.Null(box.Value);

            Press(window, Key.Tab, PhysicalKey.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.False(box.IsFocused);
            Assert.True(next.IsFocused);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ShiftTab_PadsTheMinutes_StaysInside_ThenHandsFocusBack()
    {
        var (window, previous, box, _) = NewBox();
        try
        {
            Press(window, Key.Tab, PhysicalKey.Tab);
            Type(window, "30");
            Assert.Equal("--:30", box.Text);

            Press(window, Key.Tab, PhysicalKey.Tab, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.True(box.IsFocused);
            Assert.Equal("--:30", box.Text);
            Assert.Equal(0, box.CaretIndex);

            Press(window, Key.Tab, PhysicalKey.Tab, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            Assert.False(box.IsFocused);
            Assert.True(previous.IsFocused);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ArrowKeys_StepTheSegmentUnderTheCaret_AndShiftUsesTheWiderStep()
    {
        var (window, _, box, _) = NewBox();
        try
        {
            Assert.True(box.PasteText("0930"));
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(new TimeOnly(9, 35), box.Value);
            Assert.Equal(5, box.CaretIndex);

            Press(window, Key.Up, PhysicalKey.ArrowUp, RawInputModifiers.Shift);
            Assert.Equal(new TimeOnly(9, 45), box.Value);

            Press(window, Key.Down, PhysicalKey.ArrowDown, RawInputModifiers.Shift);
            Assert.Equal(new TimeOnly(9, 35), box.Value);

            Press(window, Key.Home, PhysicalKey.Home);
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(new TimeOnly(10, 35), box.Value);
            Assert.Equal(0, box.CaretIndex);

            box.Value = new TimeOnly(23, 55);
            Press(window, Key.Home, PhysicalKey.Home);
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(new TimeOnly(0, 55), box.Value);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Wheel_StepsTheMinutes_OnlyWhileTheBoxIsFocused()
    {
        var (window, _, box, next) = NewBox();
        try
        {
            Assert.True(box.PasteText("0930"));

            Wheel(window, box, 1);
            Assert.Equal(new TimeOnly(9, 35), box.Value);

            next.Focus();
            Dispatcher.UIThread.RunJobs();
            Wheel(window, box, 1);
            Assert.Equal(new TimeOnly(9, 35), box.Value);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void LostFocus_PadsAPartialTime_UnlessPaddingIsTurnedOff()
    {
        var (window, _, box, next) = NewBox();
        try
        {
            Assert.True(box.Focus());
            Type(window, "14");
            Assert.Equal("14:--", box.Text);
            next.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("14:00", box.Text);
            Assert.Equal(new TimeOnly(14, 0), box.Value);

            var (plainWindow, _, plainBox, plainNext) = NewBox(padOnLostFocus: false);
            Type(plainWindow, "14");
            plainNext.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("14:--", plainBox.Text);
            Assert.Null(plainBox.Value);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Enter_PadsTheTime_AndLetsTheKeyBubbleToTheWindow()
    {
        var (window, _, box, _) = NewBox();
        var bubbled = 0;
        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && !e.Handled)
                bubbled++;
        }, RoutingStrategies.Bubble);
        try
        {
            Type(window, "14");
            Press(window, Key.Enter, PhysicalKey.Enter);

            Assert.Equal("14:00", box.Text);
            Assert.Equal(new TimeOnly(14, 0), box.Value);
            Assert.Equal(1, bubbled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PasteText_AcceptsTheSharedFormats_AndRejectsEverythingElse()
    {
        var (window, _, box, _) = NewBox();
        try
        {
            Assert.True(box.PasteText("930"));
            Assert.Equal(new TimeOnly(9, 30), box.Value);
            Assert.Equal("09:30", box.Text);

            Assert.False(box.PasteText("abc"));
            Assert.False(box.PasteText("25:99"));
            Assert.False(box.PasteText("9:3"));
            Assert.Equal(new TimeOnly(9, 30), box.Value);

            Assert.True(box.PasteText("9:05"));
            Assert.Equal(new TimeOnly(9, 5), box.Value);
            Assert.Equal("09:05", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FullWidthDigits_AreAccepted_WhileLettersAndPunctuationAreIgnored()
    {
        var (window, _, box, _) = NewBox();
        try
        {
            window.KeyTextInput("９");
            Assert.Equal("09:--", box.Text);
            Assert.Equal(3, box.CaretIndex);

            Type(window, "３");
            Assert.Equal("09:3-", box.Text);

            window.KeyTextInput("a");
            window.KeyTextInput("中");
            window.KeyTextInput(":");
            Assert.Equal("09:3-", box.Text);

            Type(window, "０");
            Assert.Equal("09:30", box.Text);
            Assert.Equal(new TimeOnly(9, 30), box.Value);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PseudoClasses_FollowEmptyAndIncompleteStates()
    {
        var (window, _, box, _) = NewBox();
        try
        {
            Assert.Contains(":empty", box.Classes);
            Assert.DoesNotContain(":incomplete", box.Classes);

            Type(window, "1");
            Assert.DoesNotContain(":empty", box.Classes);
            Assert.Contains(":incomplete", box.Classes);

            Type(window, "430");
            Assert.DoesNotContain(":empty", box.Classes);
            Assert.DoesNotContain(":incomplete", box.Classes);

            Press(window, Key.Back, PhysicalKey.Backspace);
            Assert.Contains(":incomplete", box.Classes);
            Press(window, Key.Back, PhysicalKey.Backspace, RawInputModifiers.Control);
            Assert.Contains(":empty", box.Classes);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ExternalValue_ReplacesTheMask_AndAForeignTextWriteIsRepaired()
    {
        var (window, _, box, _) = NewBox();
        try
        {
            box.Value = new TimeOnly(9, 5);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("09:05", box.Text);
            Assert.Equal(5, box.CaretIndex);

            box.Value = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("--:--", box.Text);
            Assert.Contains(":empty", box.Classes);

            box.Text = "garbage";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("--:--", box.Text);

            Assert.True(box.PasteText("1430"));
            box.Text = "14:3";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("14:30", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FocusingACompleteValue_PlacesTheCaretAtTheHoursWithoutSelecting()
    {
        var (window, _, box, next) = NewBox();
        try
        {
            Type(window, "1430");
            next.Focus();
            Dispatcher.UIThread.RunJobs();

            Assert.True(box.Focus());
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, box.CaretIndex);
            Assert.Equal(0, box.SelectionStart);
            Assert.Equal(0, box.SelectionEnd);
            Assert.Equal("14:30", box.Text);
        }
        finally
        {
            window.Close();
        }
    }
}
