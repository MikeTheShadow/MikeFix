using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Client;

namespace MikeFix;

/// <summary>A list of switches under headings, with a line below that says what the last one did. Knows nothing about what they switch.</summary>
internal sealed class SwitchWindow(ICoreClientAPI capi, string title) : GuiDialogGeneric(title, capi)
{
    /// <summary>A heading if it has nothing to change and isn't a <paramref name="Note"/>.</summary>
    /// <param name="Set">Is told what the switch was clicked to, and returns what it is then.</param>
    /// <param name="Choices">For something other than on and off.</param>
    /// <param name="About">Shown while the mouse is over the text. Formatted as the game's windows understand it.</param>
    /// <param name="Choose">Like <paramref name="Set"/>.</param>
    public sealed record Row(string Text, bool On = false, Func<bool, bool>? Set = null, string[]? Choices = null, string? Choice = null, Func<string, string>? Choose = null, bool Note = false, string? About = null);

    const double TextWidth = 560, ListHeight = 440, RowHeight = 32, MessageHeight = 120, NoticeHeight = 78;

    public override bool PrefersUngrabbedMouse => true;
    public override string? ToggleKeyCombinationCode => null;

    /// <summary>In place of the one with the same title, and a moment later: the chat is still handling the command, and has the keys until then.</summary>
    public static void Open(ICoreClientAPI capi, SwitchWindow window, IReadOnlyList<Row> rows, string message, string? notice = null) => capi.Event.EnqueueMainThreadTask(() =>
    {
        foreach (var old in capi.Gui.OpenedGuis.OfType<SwitchWindow>().Where(w => w.DialogTitle == window.DialogTitle).ToList()) old.TryClose();
        window.Show(rows, message, notice);
    }, "mikefix-window");

    /// <summary>It is made anew each time.</summary>
    public override void OnGuiClosed()
    {
        base.OnGuiClosed();
        capi.Event.EnqueueMainThreadTask(Dispose, "mikefix-window"); // not while it is being clicked
    }

    /// <param name="notice">Stands above the list and stays there.</param>
    public void Show(IReadOnlyList<Row> rows, string message, string? notice = null)
    {
        double top = 30 + (notice == null ? 0 : NoticeHeight);
        var above = ElementBounds.Fixed(0, 30, TextWidth + 30, NoticeHeight);
        var clip = ElementBounds.Fixed(6, top + 6, TextWidth, ListHeight);
        var inset = clip.FlatCopy().FixedGrow(6).WithFixedOffset(-6, -6);
        var bar = ElementBounds.Fixed(clip.fixedX + TextWidth + 14, top, 20, ListHeight + 12);
        // Only keeps the room: the text shrinks its own bounds to what it says at first, and later it may say more.
        var below = ElementBounds.Fixed(0, top + ListHeight + 22, TextWidth + 30, MessageHeight);
        var all = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        all.BothSizing = ElementSizing.FitToChildren;
        all.WithChildren(inset, clip, bar, below);
        if (notice != null) all.WithChildren(above);

        ClearComposers();
        var list = new GuiElementContainer(capi, ElementBounds.Fixed(0, 0, TextWidth, ListHeight));
        var composer = capi.Gui.CreateCompo("mikefix" + DialogTitle, ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle))
            .AddShadedDialogBG(all).AddDialogTitleBar(DialogTitle, () => TryClose())
            .BeginChildElements(all)
            .AddInset(inset, 3)
            .BeginClip(clip)
            .AddInteractiveElement(list, "list")
            .EndClip()
            .AddVerticalScrollbar(Scrolled, bar, "bar")
            .AddRichtext(Vtml(message), CairoFont.WhiteSmallText(), below.FlatCopy(), "message");
        if (notice != null) composer.AddRichtext(Vtml(notice), CairoFont.WhiteSmallText(), above.FlatCopy(), "notice");
        // Only now: the list passes on what part of it can be seen, else a click below the list would reach what is scrolled out of it.
        double y = 0;
        foreach (var row in rows)
        {
            bool heading = row.Set == null && row.Choices == null && !row.Note;
            if (heading && y > 0) y += 10;
            // Ends before the choices: a text takes the clicks on all of its room, also where it is empty.
            list.Add(new GuiElementStaticText(capi, row.Text, EnumTextOrientation.Left, ElementBounds.Fixed(heading ? 4 : 42, y + 5, row.Choices == null ? TextWidth - 60 : TextWidth - 150, RowHeight - 6), heading ? CairoFont.WhiteSmallText().WithWeight(Cairo.FontWeight.Bold) : CairoFont.WhiteSmallText()));
            if (row.Set is { } set)
            {
                GuiElementSwitch? one = null;
                one = new(capi, on => one!.SetValue(set(on)), ElementBounds.Fixed(8, y + 3, 24, 24), 24, 3);
                one.SetValue(row.On);
                list.Add(one);
            }
            else if (row is { Choices: { } choices, Choose: { } choose })
            {
                GuiElementDropDown? one = null;
                one = new(capi, choices, choices, Math.Max(0, Array.IndexOf(choices, row.Choice)), (to, _) => one!.SetSelectedValue(choose(to)), ElementBounds.Fixed(TextWidth - 90, y + 2, 70, 26), CairoFont.WhiteSmallText(), false);
                list.Add(one);
            }
            // Not over the switch, which it would get in the way of. Drawn above the rest, and also beyond the list.
            if (row.About is { } about) list.Add(new GuiElementHoverText(capi, about, CairoFont.WhiteSmallText(), 520, ElementBounds.Fixed(42, y + 2, TextWidth - 150, RowHeight - 4)));
            y += RowHeight;
        }
        SingleComposer = composer.EndChildElements().Compose();
        SingleComposer.GetScrollbar("bar").SetHeights((float)ListHeight, (float)Math.Max(ListHeight, list.Bounds.fixedHeight));
        TryOpen();
    }

    public void Say(string message) => SingleComposer?.GetRichtext("message").SetNewText(Vtml(message), CairoFont.WhiteSmallText());

    static string Vtml(string message) => CompatTalk.Safe(message).Replace("\r", "").Replace("\n", "<br>");

    void Scrolled(float value)
    {
        var list = SingleComposer.GetElement("list");
        list.Bounds.fixedY = -value;
        list.Bounds.CalcWorldBounds();
    }
}
