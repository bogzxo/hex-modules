using System.Globalization;
using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Link;

// This device's header, identity recovery warning, name and colour controls in the Devices window.
internal sealed partial class LinkController
{
    /* This device */

    private Label? linkThisDeviceName, linkThisDeviceStatus;
    private ToggleButton? linkThisDeviceSwitch;
    private Button? linkInviteHead;
    private UIDialog? linkThisDeviceDialog;

    private void BuildLinkHead()
    {
        StackPanel head = linkWindowHead!;
        StackPanel identity = LinkActionRow(head, 23);
        linkThisDeviceName = identity.Add(new Label { Bold = true, TextScale = LINK_HEADING, Anchor = Origin.Left, Pivot = Origin.Left });
        // How the key is kept is in the details (the menu's "This device's name and connection"), not an alarm on every window
        linkThisDeviceStatus = head.Add(LinkLine(string.Empty));
        StackPanel actions = LinkActionRow(head, 36);
        var invite = actions.Add(LinkButton(Said("link.devices_invite"), "add", () => ShowLinkDevicePage(LinkDevicePage.Invite)));
        // The orange primary is Invite while Link is on, Turn on Link while it is off (DrawLinkHead keeps it so)
        invite.Primary = LinkOn;
        linkInviteHead = invite;
        invite.Size = invite.Size with { Y = 36 };
        var join = actions.Add(LinkButton(Said("link.devices_join"), "plug", () => ShowLinkDevicePage(LinkDevicePage.Join)));
        join.Size = join.Size with { Y = 36 };
        linkThisDeviceSwitch = actions.Add(new ToggleButton(Said("link.devices_link_switch"), LinkOn)
        {
            Anchor = Origin.Left, Pivot = Origin.Left, LabelScale = LINK_TEXT, Tooltip = Said("link.devices_link_on_help")
        });
        linkThisDeviceSwitch.OnPressed = () => LinkSwitch(linkThisDeviceSwitch.State);
        Button more = actions.Add(LinkButton(Said("link.devices_more"), string.Empty));
        more.Tooltip = Said("link.devices_more_this");
        more.OnPressed = () =>
        {
            var menu = new Menu("this device");
            menu.Add(Said("link.devices_identity_details"), ShowLinkIdentityDetails, icon: "edit");
            if (LinkPort != 0)
                menu.Add(Said("link.pair_button"), () =>
                {
                    LinkStartAddressPairing();
                    ShowLinkDevicePage(LinkDevicePage.Invite);
                }, icon: "plug");
            menu.AddSeparator();
            menu.Add(Said(linkActivityShown ? "link.devices_activity_hide" : "link.devices_activity_show"), () =>
            {
                linkActivityShown = !linkActivityShown;
                linkWindowStale = true;
            }, icon: "history");
            ContextMenu.Show(chrome, more.Bounds.PointAt(Origin.TopLeft), menu);
        };
    }

    private void DrawLinkHead()
    {
        if (linkThisDeviceName is null || linkThisDeviceStatus is null || linkThisDeviceSwitch is null)
            return;
        HexLinkDevice? me = LinkDevice;
        linkThisDeviceName.Text = $"[b]{UIRichText.Literal(Said("link.devices_this_device", ("name", me?.Name ?? LinkNameWanted)))}[/b]";
        string state = Said(LinkOn ? "link.devices_on" : "link.devices_off_short");
        // The device's id is in its details (the menu), not on every line
        string detail = UIRichText.Literal(state);
        linkThisDeviceStatus.Text = Skin is { } skin ? $"[color:{HexColour(skin.Palette.DimText)}]{detail}[/color]" : detail;
        linkThisDeviceSwitch.State = LinkOn;
        if (linkInviteHead is not null)
            linkInviteHead.Primary = LinkOn;
        RefreshLinkPublicControls();
        DrawLinkIdentityWarning();
    }

    private StackPanel? linkIdentityWarning;

    private void DrawLinkIdentityWarning()
    {
        StackPanel slot = linkIdentityWarning!;
        ClearRows(slot);
        string? reason = null;
        string? label = null;
        Action? recover = null;
        LinkDeviceIdentityRecovery(ref reason, ref label, ref recover);
        slot.Visible = reason is not null;
        if (!slot.Visible)
            return;
        var panel = slot.Add(new Panel { Fill = UIFill.Horizontal, Radius = 8, Padding = new UIEdges(10, 8), Outline = Skin?.BorderColor ?? Vector4.Zero });
        var body = panel.Add(new StackPanel { Fill = UIFill.Horizontal, Spacing = 5 });
        body.Add(new Label
        {
            Text = $"[color:{HexColour(LinkWarning)}]$(warning) {UIRichText.Literal(reason ?? string.Empty)}[/color]",
            TextScale = LINK_SMALL, Wrap = true, Fill = UIFill.Horizontal, Align = Origin.Left
        });
        if (recover is not null && label is not null)
            LinkActionRow(body).Add(LinkButton(label, "warning", recover)).Danger = label == Said("link.devices_identity_reset");
    }

    private void ShowLinkIdentityDetails()
    {
        LinkTakeBodyScale();
        UIDialog dialog = UIDialog.Show(chrome, Said("link.devices_identity_details"), string.Empty, new DialogChoice(Said("link.devices_done")));
        linkThisDeviceDialog = dialog;
        dialog.Body.Add(LinkNameRow());
        dialog.Body.Add(LinkColourRow());
        if (LinkProtection == HexLinkProtection.File)
            dialog.Body.Add(LinkLine(Said("link.key_file")));
        if (LinkDevice is { } me)
            dialog.Body.Add(LinkLine(Said("link.devices_fingerprint", ("fingerprint", me.Fingerprint))));
        dialog.Body.Add(LinkLine(Said(LinkPort > 0 ? "link.window_port" : LinkOn ? "link.window_dialling" : "link.window_port_off",
            ("port", (LinkPort > 0 ? LinkPort : settings.LinkPort).ToString(CultureInfo.InvariantCulture)))));
        var found = dialog.Body.Add(new ToggleButton(Said("link.switch_discoverable"), settings.LinkDiscoverable)
        {
            Anchor = Origin.Left, Pivot = Origin.Left, LabelScale = LINK_TEXT, Tooltip = Said("settings_catalog.link_discoverable_help")
        });
        found.OnPressed = () =>
        {
            settings.LinkDiscoverable = found.State;
            SaveSettings();
            SettingsPage?.Refresh("link_discoverable");
            ApplyLink();
        };
        AddLinkPublicControls(dialog.Body);
        dialog.Closed = () =>
        {
            linkPublicStatus = null;
            linkThisDeviceDialog = null;
            linkNameBox = null;
            linkNameSeen = null;
        };
        linkWindowStale = true;
        linkNameBox?.Focus();
    }

    // The colours a device can pick for itself, the presence ones and a few more
    private static readonly string[] LINK_PICKABLE_COLOURS =
        ["#ED8C33", "#59B3F2", "#BF73F2", "#59D98C", "#F2668C", "#F2D94D", "#4DD9D9", "#F2F2F2", "#A6E04D", "#E05A4D"];

    // The colour this device is drawn in on every linked screen, its caret, its dot beside the files it edits, its Link
    // Chat lines. Only this device picks it, kept in link_colour and said with its hello; Automatic is its id's
    private UIComponent LinkColourRow()
    {
        var row = new StackPanel { Direction = UIDirection.Horizontal, Spacing = 6.0f, Fill = UIFill.Horizontal, Size = new Vector2(0, LINK_ROW) };
        row.Add(new Label { Text = Said("link.colour_label"), TextScale = LINK_TEXT, Size = new Vector2(75, LINK_ROW), Align = Origin.Left, Anchor = Origin.Left, Pivot = Origin.Left });
        var swatches = new List<Button>();
        void Pick(string colour)
        {
            if (colour == settings.LinkColour)
                return;
            settings.LinkColour = colour;
            foreach (Button each in swatches)
                each.Selected = each.Tooltip == colour;
            SaveSettings();
            SettingsPage?.Refresh("link_colour");
            LinkPickColour(LinkDevice?.Id ?? string.Empty, colour);
            link?.WorkspaceMoved();
        }
        foreach (string colour in LINK_PICKABLE_COLOURS)
        {
            string picked = colour;
            var swatch = new Button
            {
                Size = new Vector2(LINK_ROW, LINK_ROW), Animated = false, Selected = colour == settings.LinkColour,
                Anchor = Origin.Left, Pivot = Origin.Left, Tooltip = colour, OnPressed = () => Pick(picked)
            };
            swatches.Add(row.Add(swatch));
            // A label takes no pointer, the press is the button's
            swatch.Add(new Label { Text = "$(circle-filled)", Anchor = Origin.Center, Pivot = Origin.Center, Align = Origin.Center, TextScale = 0.16f, Color = LinkColourOf(colour) ?? Vector4.One });
        }
        row.Add(LinkButton(Said("link.colour_automatic"), "discard", () => Pick(string.Empty)));
        return row;
    }

    // The name this device goes by, typed in and kept in link_name, the machine's own name when it's left empty
    private UIComponent LinkNameRow()
    {
        var row = new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8.0f, Fill = UIFill.Horizontal, Size = new Vector2(0, LINK_ROW) };
        row.Add(new Label { Text = Said("link.name_label"), TextScale = LINK_TEXT, Size = new Vector2(75, LINK_ROW), Align = Origin.Left, Anchor = Origin.Left, Pivot = Origin.Left });
        linkNameBox = row.Add(new TextBox
        {
            Text = settings.LinkName, Placeholder = HexLinkNames.Clean(System.Environment.MachineName) ?? string.Empty, MaxLength = HexLinkNames.MOST,
            Size = new Vector2(140, LINK_ROW), Anchor = Origin.Left, Pivot = Origin.Left, Tooltip = Said("settings_catalog.link_name_help")
        });
        void Keep()
        {
            // Cleaned as every device's name is, 40 characters at the most, empty for the machine's own
            string named = HexLinkNames.Clean(linkNameBox?.Text) ?? string.Empty;
            if (linkNameBox is not null && linkNameBox.Text != named)
                linkNameBox.Text = named;
            if (named == settings.LinkName)
                return;
            settings.LinkName = named;
            SaveSettings();
            SettingsPage?.Refresh("link_name");
            ApplyLink();
            LinkTakeName();
            Say(Said("link.renamed_here", ("name", LinkNameWanted)));
        }

        linkNameBox.OnSubmitted = _ => Keep();
        row.Add(new Button { Label = Said("link.name_keep"), Size = new Vector2(55, LINK_ROW), LabelScale = LINK_TEXT, Animated = false, Anchor = Origin.Left, Pivot = Origin.Left, OnPressed = Keep });
        // Back to the machine's own name, the setting emptied
        row.Add(LinkButton(Said("link.name_reset"), "discard", () =>
        {
            if (linkNameBox is not null)
                linkNameBox.Text = string.Empty;
            Keep();
        }));
        var holder = new StackPanel { Spacing = 4.0f, Fill = UIFill.Horizontal };
        holder.Add(row);
        linkNameSeen = holder.Add(LinkLine(Said("link.name_seen_as", ("name", LinkDevice?.Name ?? LinkNameWanted))));
        linkNameSeen.Padding = new UIEdges(83, 0, 0, 0);
        return holder;
    }
}
