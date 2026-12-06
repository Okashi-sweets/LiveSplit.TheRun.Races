using System;
using System.Drawing;
using System.Windows.Forms;
using System.Xml;
using LiveSplit.Model;
using LiveSplit.UI;
using LiveSplit.UI.Components;

namespace LiveSplit.TheRun.Races;

public sealed class RaceInformationComponent : InfoTextComponent, IComponent
{
    private Font measuredFont;
    private float horizontalWidth = 120;
    private readonly RaceSession session;
    internal RaceInformationComponent(RaceSession session = null) : base(string.Empty, string.Empty) =>
        this.session = session ?? TheRunRaceProvider.Session;

    public new string ComponentName => TheRunFactory.Component;
    public new float HorizontalWidth => horizontalWidth;

    public override void PrepareDraw(LiveSplitState state, LayoutMode mode)
    {
        base.PrepareDraw(state, mode);
        NameLabel.ForeColor = ValueLabel.ForeColor = state.LayoutSettings.TextColor;
        NameLabel.HasShadow = ValueLabel.HasShadow = state.LayoutSettings.DropShadows;
    }

    public new void DrawHorizontal(Graphics g, LiveSplitState state, float height, Region clipRegion) =>
        DrawTwoRows(g, state, HorizontalWidth, height);

    public new void Update(IInvalidator invalidator, LiveSplitState state, float width, float height, LayoutMode mode)
    {
        (InformationName, InformationValue) = session.Information;
        PrepareDraw(state, mode);
        if (mode == LayoutMode.Horizontal && !Equals(measuredFont, state.LayoutSettings.TextFont))
        {
            measuredFont = state.LayoutSettings.TextFont;
            horizontalWidth = Math.Max(
                TextRenderer.MeasureText("Countdown at", measuredFont).Width,
                Math.Max(TextRenderer.MeasureText("00/00 00:00", measuredFont).Width,
                    TextRenderer.MeasureText("Awaiting Live Data", measuredFont).Width)) + 10;
            horizontalWidth = Math.Max(horizontalWidth, TextRenderer.MeasureText("999th / 999 (999)", measuredFont).Width + 10);
        }
        base.Update(invalidator, state, width, height, mode);
    }

    public new Control GetSettingsControl(LayoutMode mode) => null;
    public new XmlNode GetSettings(XmlDocument document) => document.CreateElement("Settings");
    public new void SetSettings(XmlNode settings) { }
    public int GetSettingsHashCode() => 0;
}
