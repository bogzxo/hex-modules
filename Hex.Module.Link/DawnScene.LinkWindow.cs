using System.Globalization;
using System.Numerics;

using Hex.Core.Modules;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Link;

// Devices window lifecycle, layout, per-tick updates and steering indicator.
internal sealed partial class LinkController
{
    // The window's size as it opens and the least it goes to
    private static readonly Vector2 LINK_WINDOW_SIZE = new(780, 640), LINK_WINDOW_LEAST = new(480, 360);

    // How many lines of the audit log the window shows
    private const int LINK_ACTIVITY_LINES = 14;

    // The small print of the window's rows and their headings
    // Sized as the Settings window's rows are, from the look's body text: titles and sentences at its size, help a little under
    private static float linkBodyScale = 0.16f;
    // The Settings rows draw their title and their help at this one size (SettingRow: page.RowTitleScale and page.RowBodyScale are
    // both the skin's body size times the page's zoom), so the help-sized text is the same size too, only dim
    private static float LINK_SMALL => linkBodyScale;
    private static float LINK_TEXT => linkBodyScale;
    private static float LINK_HEADING => linkBodyScale;

    // The body size the window's text follows, put right as the window is made and drawn
    private void LinkTakeBodyScale()
    {
        if (Skin is { } skin && skin.TextScale > 0.0f)
            linkBodyScale = skin.TextScale * Math.Clamp(settingsPageZoom, 1.0f, 1.3f);
    }

    // How tall the window's buttons and boxes are
    private const float LINK_ROW = 28.0f;

    private WindowPanel? linkWindow;
    private bool linkActivityShown, linkDeviceRowsNarrow;
    private ScrollPanel? linkDevicesScroll;
    private StackPanel? linkWindowColumn;
    private StackPanel? linkWindowHead, linkWindowDevices, linkWindowNearby, linkWindowActivity;
    private TextBox? linkNameBox, linkAddressBox;
    private Label? linkPairingCountdown, linkNameSeen;

    // Whether the window's parts are to be made again, and the second the countdown was last written for
    private bool linkWindowStale;
    private int linkCountdownShown = -1;

    /// <summary>The window in the View menu, as the wiring makes the status item.</summary>
    private void BuildLinkUi()
    {
        commands.Add("View/panels", Said("link.menu"), ShowLinkWindow, icon: "link");
        commands.Add("View/panels", Said("link.talk.share_menu"), LinkShareSelection, "Ctrl+K L", "comment-discussion", UIKeyUse.BoundWhileTyping)
            .IsEnabled = () => LinkPeers.Count > 0 && document.IsText;
    }

    // A menu of the devices linked now, the one picked cut (and not dialled again until it's connected by hand)
    private void LinkDisconnectCommand()
    {
        List<(string Text, Action Picked)> devices = [.. LinkPeers.Select(peer => (LinkNameOf(peer.Device.Id, peer.Device.Name), (Action)(() =>
        {
            LinkDisconnect(peer.Device.Id);
            Say(Said("link.disconnected", ("device", LinkNameOf(peer.Device.Id, peer.Device.Name))));
        })))];
        if (devices.Count == 0)
        {
            Say(Said("link.disconnect_none"));
            return;
        }

        ChooseFrom(Said("link.disconnect_title"), Said("link.disconnect_text"), devices);
    }

    /// <summary>Link's Devices window closed when it is up, for a caller that is about to open something over it.</summary>
    internal void CloseLinkWindow()
    {
        if (linkWindow is { } open)
        {
            open.Close();
            linkWindow = null;
        }
    }

    /// <summary>Link's window brought up, the one up already given the keys rather than another made over it.</summary>
    internal void ShowLinkWindow()
    {
        if (!HexModules.IsEnabled(HexModuleId.Link))
            return;
        LinkTakeBodyScale();
        if (linkWindow is { } open)
        {
            // One Esc put away stays made but isn't on the screen: made again rather than given keys it can't use
            if (open.Parent is not null && open.Visible)
            {
                open.TakeKeyboard();
                return;
            }

            open.Close();
            linkWindow = null;
        }

        var window = new WindowPanel(Said("link.window_title"))
        {
            Icon = "link",
            Size = Vector2.Clamp(chrome.Root.Bounds.Size - new Vector2(30, 60), LINK_WINDOW_LEAST, LINK_WINDOW_SIZE),
            MinSize = LINK_WINDOW_LEAST
        };
        DressWindow(window);
        // Solid, the rows of devices read through glass had the editor behind them showing through. In the Acrylic look
        // the in-app acrylic, which is opaque, so nothing shows through it either
        window.Glass = frame.AcrylicPopup;
        window.BeforeEscape = () =>
        {
            // Escape lets go of a box being typed into first, and closes the window when nothing is edited
            if (chrome.Compositor.Focus is TextBox && window.Holds(chrome.Compositor.Focus))
            {
                window.TakeKeyboard();
                return true;
            }
            return false;
        };
        window.OnClosed = () =>
        {
            window.Parent?.Remove(window);
            LinkChanged -= LinkWindowChanged;
            // A window that sank away after another was made (the conflict picker puts it away, a press later it is opened
            // again) must not take the new one's parts with it
            if (linkWindow is not null && !ReferenceEquals(linkWindow, window))
                return;
            linkWindow = null;
            linkOnboardingDialog?.Close();
            linkThisDeviceDialog?.Close();
            linkWindowHead = linkWindowDevices = linkWindowNearby = linkWindowActivity = linkWindowShare = linkIdentityWarning = null;
            linkThisDeviceName = linkThisDeviceStatus = null;
            linkThisDeviceSwitch = null;
            linkNameBox = linkAddressBox = null;
            linkPairingCountdown = linkNameSeen = linkJoinStatus = null;
            linkJoinSubmit = linkCopyInvite = null;
            linkDevicesScroll = null;
            linkWindowColumn = null;
            linkDevicePage = LinkDevicePage.Overview;
            linkLatencies.Clear();
            linkOfflineRows.Clear();
        };

        var scroll = window.Add(new ScrollPanel { Fill = UIFill.Both, Padding = new UIEdges(18, 14, 12, 16) });
        linkDevicesScroll = scroll;
        var column = scroll.Add(new StackPanel { Spacing = 10.0f, Fill = UIFill.Horizontal });
        linkWindowColumn = column;

        linkIdentityWarning = column.Add(new StackPanel { Fill = UIFill.Horizontal });
        linkWindowHead = column.Add(new StackPanel { Spacing = 4, Fill = UIFill.Horizontal });
        BuildLinkHead();
        linkWindowDevices = column.Add(new StackPanel { Spacing = 8, Fill = UIFill.Horizontal });
        linkWindowShare = column.Add(new StackPanel { Spacing = 6, Fill = UIFill.Horizontal });
        linkWindowActivity = column.Add(new StackPanel { Spacing = 2, Fill = UIFill.Horizontal });

        linkWindow = window;
        LinkChanged += LinkWindowChanged;
        chrome.Root.Add(window);
        DrawLinkWindow();
        window.TakeKeyboard();
    }

    // Something of Link's moved, the window's parts made again on this tick or, under a held button, the next one free
    private void LinkWindowChanged() => linkWindowStale = true;

    /// <summary>
    /// Every tick, before anything else of Link's: the window's parts made again when they're stale, the countdown
    /// written again when its second moved, and the status item put right as a device stops steering. Nothing at all
    /// while the window's closed and nothing steers.
    /// </summary>
    private void UpdateLinkUi()
    {
        if (linkSteeringShown && !LinkSteeringNow)
            linkDirty = true;
        UpdateLinkPairingDialog();
        LinkRemoteTick();
        if (link is not null)
        {
            LinkSayGrantsMoved();
            TickLinkAutoShare();
            TickLinkWorkspaceOffers();
        }
        // A window put away (Esc) stays made but isn't on screen: nothing of it is looked at or drawn until it is shown again
        if (linkWindow is not { Parent: not null, Visible: true })
            return;

        bool narrow = linkWindow.Bounds.Width < 615;
        if (narrow != linkDeviceRowsNarrow)
        {
            linkDeviceRowsNarrow = narrow;
            linkWindowStale = true;
        }
        TickLinkDeviceRows();
        TickLinkInviteCopy();
        if (linkWindowStale && !chrome.Compositor.Pointer.Down)
        {
            linkWindowStale = false;
            DrawLinkWindow();
        }

        // The window grows to what it shows, up to four fifths of the screen's height, and never shrinks under the person's hand
        if (linkWindowColumn is { } content && content.Bounds.Height > 0.0f && !linkWindowStale)
        {
            float wanted = MathF.Min(content.Bounds.Height + 78.0f, chrome.Root.Bounds.Height * 0.8f);
            if (wanted > linkWindow.Size.Y + 2.0f)
                linkWindow.Size = linkWindow.Size with { Y = wanted };
        }

        if (linkPairingCountdown is not null)
        {
            int left = LinkPairingUntil is { } until ? Math.Max(0, (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds)) : 0;
            if (left != linkCountdownShown)
            {
                linkCountdownShown = left;
                string leftText = UIRichText.Literal(Said("link.pairing_left", ("time", $"{left / 60}:{(left % 60).ToString("00", CultureInfo.InvariantCulture)}")));
                linkPairingCountdown.Text = left < 30 ? $"[color:{HexColour(LinkWarning)}]{leftText}[/color]" : leftText;
                if (left == 0)
                {
                    linkInviteExpired = true;
                    linkWindowStale = true;
                }
            }
        }
    }

    // Every part of the window made again from what Link says now
    private void DrawLinkWindow()
    {
        if (linkWindow is null)
            return;
        DrawLinkHead();
        DrawLinkPairing();
        DrawLinkDevices();
        DrawLinkShare();
        DrawLinkNearby();
        DrawLinkActivity();
        // Badge now guarantees 4.5:1 ink contrast on light surfaces natively.
        if (linkNameBox is not null && chrome.Compositor.Focus != linkNameBox && linkNameBox.Text != settings.LinkName)
            linkNameBox.Text = settings.LinkName;
        if (linkNameBox is not null)
            linkNameBox.Placeholder = HexLinkNames.Clean(System.Environment.MachineName) ?? string.Empty;
        if (linkNameSeen is not null)
            linkNameSeen.Text = UIRichText.Literal(Said("link.name_seen_as", ("name", LinkDevice?.Name ?? LinkNameWanted)));
    }

    /* Steering, for the status item */

    // When a device last asked for something Steer allows here (Environment.TickCount64), and whether the item breathes
    private long linkSteeredAt = long.MinValue / 2;
    private bool linkSteeringShown;

    // How long after a Steer request the status item keeps breathing
    private const long LINK_STEERING_MS = 6000;

    /// <summary>A device asked for something Steer allows here, from the link's thread: the status item breathes a while.</summary>
    private void LinkSteered()
    {
        Interlocked.Exchange(ref linkSteeredAt, System.Environment.TickCount64);
        LinkMoved();
    }

    /// <summary>Whether a device steered something here in the last few seconds.</summary>
    private bool LinkSteeringNow => System.Environment.TickCount64 - Interlocked.Read(ref linkSteeredAt) < LINK_STEERING_MS && LinkPeers.Count > 0;
}
