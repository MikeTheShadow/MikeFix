using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Client;

namespace MikeFix;

/// <summary>Shows the report about stutter, with buttons for what the commands do. Knows nothing about either.</summary>
internal sealed class StutterWindow(ICoreClientAPI capi) : GuiDialogGeneric("Benchmark", capi)
{
    public readonly record struct Button(string Text, Action Do);

    const double TextWidth = 640, TextHeight = 440, ButtonWidth = 152, Gap = 10;
    Func<string?>? live;
    float sinceLive;

    public override bool PrefersUngrabbedMouse => true;
    public override string? ToggleKeyCombinationCode => null;

    /// <param name="text">As the chat understands it.</param>
    /// <param name="buttons">In one row.</param>
    /// <param name="times">What can be picked in the row below, in minutes, for <paramref name="start"/>.</param>
    /// <param name="live">What the text is from then on, asked every second. Null for no change.</param>
    public void Show(string text, List<Button> buttons, int[] times, Action<int> start, Func<string?>? live = null)
    {
        (this.live, sinceLive) = (live, 0);
        var clip = ElementBounds.Fixed(6, 36, TextWidth, TextHeight);
        var inset = clip.FlatCopy().FixedGrow(6).WithFixedOffset(-6, -6);
        var bar = ElementBounds.Fixed(clip.fixedX + TextWidth + 14, 30, 20, TextHeight + 12);
        var inside = ElementBounds.Fixed(0, 0, TextWidth - 6, TextHeight);
        var all = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        all.BothSizing = ElementSizing.FitToChildren;
        all.WithChildren(inset, clip, bar);

        ClearComposers();
        var composer = capi.Gui.CreateCompo("mikefixstutter", ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle))
            .AddShadedDialogBG(all).AddDialogTitleBar(DialogTitle, () => TryClose())
            .BeginChildElements(all)
            .AddInset(inset, 3)
            .BeginClip(clip)
            .AddRichtext(Vtml(text), CairoFont.WhiteSmallText(), inside, "text")
            .EndClip()
            .AddVerticalScrollbar(Scrolled, bar, "bar");
        double y = 36 + TextHeight + 18;
        for (int i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            // At once, not as a task: those run within a frame, where some settings must not change.
            composer.AddSmallButton(button.Text, () => { button.Do(); return true; }, ElementBounds.Fixed(i * (ButtonWidth + Gap), y, ButtonWidth, 28));
        }
        if (times.Length > 0)
        {
            if (buttons.Count > 0) y += 38;
            int picked = times[0];
            composer.AddDropDown([.. times.Select(t => t.ToString())], [.. times.Select(t => $"{t} minutes")], 0, (to, _) => picked = int.Parse(to), ElementBounds.Fixed(0, y, ButtonWidth, 28), "time")
                .AddSmallButton("Start", () => { start(picked); return true; }, ElementBounds.Fixed(ButtonWidth + Gap, y, ButtonWidth, 28));
        }
        SingleComposer = composer.EndChildElements().Compose();
        SingleComposer.GetScrollbar("bar").SetHeights((float)TextHeight, (float)Math.Max(TextHeight, SingleComposer.GetRichtext("text").Bounds.fixedHeight));
        TryOpen(); // takes the keys also if it is open already
    }

    static string Vtml(string text) => text.Replace("\r", "").Replace("\n", "<br>");

    public override void OnRenderGUI(float deltaTime)
    {
        if (live != null && (sinceLive += deltaTime) >= 1)
        {
            sinceLive = 0;
            if (live() is { } text) SingleComposer.GetRichtext("text").SetNewText(Vtml(text), CairoFont.WhiteSmallText());
        }
        base.OnRenderGUI(deltaTime);
    }

    void Scrolled(float value)
    {
        var text = SingleComposer.GetRichtext("text");
        text.Bounds.fixedY = -value;
        text.Bounds.CalcWorldBounds();
    }
}
