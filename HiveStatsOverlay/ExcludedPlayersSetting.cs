using System.Text.Json.Nodes;
using OnixRuntime.Api;
using OnixRuntime.Api.Inputs;
using OnixRuntime.Api.Maths;
using OnixRuntime.Api.OnixClient;
using OnixRuntime.Api.OnixClient.Settings;
using OnixRuntime.Api.Rendering;

namespace HiveStatsOverlay;

internal sealed class ExcludedPlayersSetting(OnixModule module)
    : OnixSettingCustom(
        module,
        Onix.Client.SettingRegistry.RegisterSettingType<ExcludedPlayersSettingRenderer>("excluded_players"),
        "excluded_username",
        "Excluded Players",
        "",
        null,
        false)
{
    private volatile string valueText = "wsppdaniel, beavermone, veqlia, bluupur";
    public string ValueText => valueText;

    public void SetText(string text, bool isInit = false)
    {
        if (ValueText == text)
            return;

        valueText = text;
        CallValueChangedCallback(isInit);
    }

    public override JsonNode? Save() => JsonValue.Create(ValueText);

    public override void Load(JsonNode value) => SetText(value.GetValue<string>() ?? "", isInit: true);
}

internal sealed class ExcludedPlayersSettingRenderer : OnixSettingRenderer
{
    private const float Padding = 2f;
    private const float TextScale = 1f;
    private const string ClearLabel = "Clear";

    private readonly ExcludedPlayersSetting setting;
    private readonly OnixTextbox textbox;
    private readonly OnixSettingRegistry registry;

    public ExcludedPlayersSettingRenderer(OnixSetting setting) : base(setting)
    {
        this.setting = (ExcludedPlayersSetting)setting;
        textbox = new OnixTextbox(256, this.setting.ValueText, "separate with commas");
        registry = Onix.Client.SettingRegistry;
        registry.OnSettingMenuClosed += BlurTextbox;
    }

    public override float GetHeight(RendererDirect2D gfx) =>
        gfx.MeasureText("Ag", TextScale).Y + Padding * 4f;

    public override bool Render(RendererDirect2D gfx, Vec2 size, Vec2 mousePosition, InputKey.ClickType click,
        bool mouseInside, bool lmbDown, bool rmbDown)
    {
        Vec2 clearLabelSize = gfx.MeasureText(ClearLabel, TextScale);
        Vec2 nameSize = gfx.MeasureText(setting.Name, TextScale);
        float inputLeft = Math.Min(nameSize.X + Padding * 4f, size.X * 0.45f);
        Rect button = new(size.X - clearLabelSize.X - Padding * 5f, Padding, size.X - Padding, size.Y - Padding);
        Rect input = new(inputLeft, button.Y, button.X - Padding, button.W);

        if (textbox.IsFocused)
        {
            setting.SetText(textbox.Text);
            if (textbox.HasConfirmedText || setting.IsLocked)
                BlurTextbox();
        }
        else if (textbox.Text != setting.ValueText)
            textbox.Text = setting.ValueText;

        bool overButton = mouseInside && button.Contains(mousePosition);
        bool overInput = mouseInside && input.Contains(mousePosition);
        bool handled = false;
        if (click == InputKey.ClickType.Left)
        {
            if (!setting.IsLocked && overButton)
            {
                textbox.IsFocused = false;
                textbox.Clear();
                setting.SetText("");
                handled = true;
            }
            else if (!setting.IsLocked && overInput)
            {
                textbox.IsFocused = true;
                handled = true;
            }
            else
                BlurTextbox();
        }

        OnixClientThemeV3 theme = Onix.Client.ThemeV3;
        Rect label = new(0f, 0f, inputLeft - Padding, size.Y);
        using (gfx.PushClippingRectangleWithin(label))
            gfx.RenderText(new Vec2(Padding, (size.Y - nameSize.Y) / 2f), theme.Text, setting.Name, TextScale);
        textbox.Render(input, OnixTextbox.CursorVisibility.BlinkingWhenFocused);
        gfx.FillRoundedRectangle(button, setting.IsLocked ? theme.Disabled : theme.Button, Padding);
        if (overButton && !setting.IsLocked)
            gfx.FillRoundedRectangle(button, theme.Highlight, Padding);
        gfx.RenderText(button.Center - clearLabelSize / 2f, theme.Text, ClearLabel, TextScale);
        return handled;
    }

    private void BlurTextbox()
    {
        if (!textbox.IsFocused)
            return;

        setting.SetText(textbox.Text);
        textbox.IsFocused = false;
    }

    public override void PreDispose(RendererDirect2D? gfx)
    {
        registry.OnSettingMenuClosed -= BlurTextbox;
        textbox.IsFocused = false;
        textbox.Dispose();
        base.PreDispose(gfx);
    }
}
