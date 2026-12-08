using System.Numerics;

using Horizon.Platform;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Link;

// Pairing confirmation on each device. Address pairing shows the comparison code. Invites show verified identity.
internal sealed partial class LinkController
{
    // How large the code is written, and how long a pairing that ended is said in the dialog before it closes
    private const float LINK_CODE_SCALE = 0.48f;
    private const long LINK_ENDED_SHOWN_MS = 2500;

    // The switches of the dialog up, the line that says why it ended and when it closes by itself after that
    private ToggleButton? linkPairView, linkPairSteer, linkPairEdit, linkPairPredict, linkPairPorts, linkPairAi, linkPairManage;
    private Label? linkPairEnded;
    private LinkPairingAsk? linkPairAwaitingPeer;
    private long linkPairCloseAt;

    /// <summary>The code as it's read out, three digits, a gap, three digits.</summary>
    internal static string LinkCodeGrouped(string code) => code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;

    /// <summary>What's ticked in the pairing dialog, nothing when it isn't up. For the self test and the Pair button.</summary>
    internal HexLinkRights LinkPairTicked => LinkPairRights(
        linkPairView?.State == true, linkPairSteer?.State == true, linkPairEdit?.State == true,
        linkPairPredict?.State == true, linkPairPorts?.State == true, linkPairAi?.State == true,
        linkPairManage?.State == true);

    /// <summary>The rights the pairing dialog's switches make, every one of them (view, steer, edit, completions, ports, AI models, manage).</summary>
    internal static HexLinkRights LinkPairRights(bool view, bool steer, bool edit, bool predict, bool ports, bool ai, bool manage = false) =>
        (view ? HexLinkRights.View : HexLinkRights.None)
        | (steer ? HexLinkRights.Steer : HexLinkRights.None)
        | (edit ? HexLinkRights.Edit : HexLinkRights.None)
        | (predict ? HexLinkRights.Predict : HexLinkRights.None)
        | (ports ? HexLinkRights.Ports : HexLinkRights.None)
        | (ai ? HexLinkRights.Ai : HexLinkRights.None)
        | (manage ? HexLinkRights.Manage : HexLinkRights.None);

    /// <summary>A pairing asked about with the dialog, one up already for another pairing declined and closed first.</summary>
    private void ShowLinkPairing(LinkPairingAsk ask)
    {
        if (ask.IsDecided)
            return;

        linkPairingPending?.Decide(null);
        CloseLinkPairingDialog();
        linkPairingPending = ask;
        linkReopenJoin = !ask.Host && linkJoining && linkDevicePage == LinkDevicePage.Join;
        linkDirty = true;
        linkPairCloseAt = 0;

        string device = LinkDeviceLabel(ask.Other);
        UIDialog dialog = UIDialog.Show(chrome, Said("link.pair_dialog_title", ("device", device)), string.Empty,
            new DialogChoice(Said("link.pair_go")),
            new DialogChoice(Said("link.pair_cancel")));
        linkPairingDialog = dialog;
        foreach (Button button in dialog.Buttons)
        {
            button.Style = string.Empty;
            button.Animated = false;
        }
        StackPanel body = dialog.Body;
        float wide = Math.Clamp(chrome.Root.Bounds.Width - 80, 350, 460);
        body.Size = new Vector2(wide, 0);
        body.Spacing = 7;

        LinkTakeBodyScale();
        linkGrantChoicesOpen = false;
        if (ask.Invited)
            body.Add(LinkLine(Said("link.devices_invite_verified")));
        else
        {
            var codeRow = body.Add(new Panel { Size = new Vector2(wide, 64), Anchor = Origin.Left, Color = (Skin?.Palette.Field ?? new Vector4(0, 0, 0, 0.3f)) with { W = 0.5f }, Radius = 8, Outline = Skin?.BorderColor ?? Vector4.Zero });
            codeRow.Add(new Label { Text = $"[b]{LinkCodeGrouped(ask.Code)}[/b]", TextScale = LINK_CODE_SCALE, Anchor = Origin.Center, Pivot = Origin.Center, Tooltip = Said("link.pair_code_tip") });
            body.Add(new Label { Text = UIRichText.Literal(Said("link.pair_check_digits", ("device", device))), TextScale = LINK_TEXT, Wrap = true, Size = new Vector2(wide, 0), Align = Origin.TopLeft, Anchor = Origin.Left });
        }

        // What it may do in one sentence, the choices behind Change; where it is and its id behind Details
        ToggleButton[] toggles = LinkGrantControls(body, ask.Preset ?? HexLinkPreset.Custom, ask.InitialRights,
            (_, rights) => dialog.Buttons[0].Enabled =
                dialog.Body.Enabled && ask.CanApprove(rights) && !ask.IsDecided && !ask.Ended.IsCancellationRequested,
            showBoth: true, hostOffer: ask.Host ? null : ask.Terms?.HostGrants, allowNone: ask.CanApproveNone,
            partnerName: device, requested: ask.Host ? ask.Terms?.HostRequests : null, collapse: true);
        var details = body.Add(new StackPanel { Spacing = 2, Fill = UIFill.Horizontal, Visible = false });
        details.Add(LinkLine(Said("link.pair_fingerprint", ("fingerprint", ask.Other.Fingerprint))));
        details.Add(LinkLine(ask.Address));
        LinkActionRow(body).Add(LinkButton(Said("link.devices_details"), string.Empty, () => details.Visible = !details.Visible));
        linkPairView = toggles[0];
        linkPairSteer = toggles[1];
        linkPairEdit = toggles[2];
        linkPairPredict = toggles[3];
        linkPairPorts = toggles[4];
        linkPairAi = toggles[5];
        linkPairManage = toggles[6];
        linkPairEnded = body.Add(new Label { Text = string.Empty, Wrap = true, Size = new Vector2(wide, 0), Align = Origin.TopLeft, Anchor = Origin.Left, Visible = false });
        dialog.Buttons[0].Enabled = ask.CanApprove(ask.InitialRights);
        WireLinkPairingApproval(dialog, linkPairEnded, ask, () => LinkPairTicked, () => settings.LinkPairBiometrics,
            PlatformBiometrics.Current, PostLink, (granted, authenticated) =>
            {
                if (ask.ShareOnJoin && (granted & HexLinkRights.View) != 0)
                    linkShareAfterPairing = ask.Other.Id;
                if (authenticated)
                    linkPairAwaitingPeer = ask;
                linkDirty = true;
            });
        // The pairing ending without this side's answer said in the dialog, then it closes
        CancellationTokenRegistration endedRegistration = ask.Ended.Register(() => PostLink(() => LinkPairingEndedThere(dialog)));
        dialog.Closed += () =>
        {
            endedRegistration.Dispose();
            linkDirty = true;
            if (linkPairingDialog == dialog)
                linkPairingDialog = null;
            if (linkPairAwaitingPeer == ask)
                linkPairAwaitingPeer = null;
        };
    }

    internal static void WireLinkPairingApproval(UIDialog dialog, Label waitingStatus, LinkPairingAsk ask, Func<HexLinkRights> rights,
        Func<bool> biometricsEnabled, IPlatformBiometrics biometrics, Action<Action> post, Action<HexLinkRights, bool> paired)
    {
        CancellationTokenSource? pending = null;
        dialog.Closed += () =>
        {
            if (pending is { } attempt)
            {
                pending = null;
                attempt.Cancel();
                attempt.Dispose();
            }
            ask.Decide(null);
        };

        dialog.Buttons[0].OnPressed = () =>
        {
            if (!dialog.IsOpen || pending is not null || ask.IsDecided || ask.Ended.IsCancellationRequested)
                return;

            HexLinkRights granted = rights();
            if (!ask.CanApprove(granted))
                return;

            if ((granted & ~HexLinkRights.View) == 0 || !biometricsEnabled() || !biometrics.IsAvailable)
            {
                Approve(granted, authenticated: false);
                return;
            }

            dialog.Body.Enabled = false;
            foreach (Button button in dialog.Buttons)
                button.Enabled = false;
            pending = CancellationTokenSource.CreateLinkedTokenSource(ask.Ended);
            _ = Authenticate(granted, pending);
        };

        void Approve(HexLinkRights granted, bool authenticated)
        {
            if (authenticated)
            {
                waitingStatus.Text = UIRichText.Literal(Said("link.pair_auth_waiting"));
                waitingStatus.Visible = true;
            }

            paired(granted, authenticated);
            ask.Decide(granted);
            if (!authenticated)
                dialog.Close();
        }

        async Task Authenticate(HexLinkRights granted, CancellationTokenSource attempt)
        {
            CancellationToken cancellation = attempt.Token;
            BiometricAuthenticationResult result;
            try
            {
                result = await biometrics.AuthenticateWithResultAsync("Approve expanded access for this Hex Link pairing", cancellation)
                    .WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = BiometricAuthenticationResult.Cancelled;
            }
            catch (Exception)
            {
                result = BiometricAuthenticationResult.Failed;
            }

            if (cancellation.IsCancellationRequested)
                return;

            post(() =>
            {
                if (pending != attempt)
                    return;
                pending = null;
                attempt.Dispose();
                if (!dialog.IsOpen || ask.IsDecided || ask.Ended.IsCancellationRequested)
                    return;

                if (result == BiometricAuthenticationResult.Succeeded)
                {
                    Approve(granted, authenticated: true);
                    return;
                }

                dialog.Body.Enabled = true;
                dialog.Buttons[0].Enabled = ask.CanApprove(rights());
                dialog.Buttons[1].Enabled = true;
            });
        }
    }

    internal static bool CloseLinkPairingAfterPeerDecision(UIDialog? dialog, LinkPairingAsk waiting, HexLinkPairResult result)
    {
        if (dialog is not { IsOpen: true } || !result.DecisionToken.CanBeCanceled || result.DecisionToken != waiting.Ended)
            return false;

        dialog.Close();
        return true;
    }

    internal static string LinkPairResultNotice(HexLinkPairResult result, string device) =>
        result.Paired
            ? Said("link.paired", ("device", device), ("granted", LinkRightsSaid(result.Granted)))
            : Said("link.pair_failed", ("device", device), ("why", LinkPairReasonSaid(result.Reason)));

    // A pairing that ended while its dialog was up: why, in the dialog, its buttons let go of, closed a moment later
    private void LinkPairingEndedThere(UIDialog dialog)
    {
        if (!dialog.IsOpen || linkPairingDialog != dialog || linkPairEnded is null)
            return;
        linkPairEnded.Text = $"[color:{HexColour(LinkWarning)}]$(warning) {UIRichText.Literal(Said("link.pair_ended"))}[/color]";
        linkPairEnded.Visible = true;
        dialog.Buttons[0].Enabled = false;
        linkPairCloseAt = System.Environment.TickCount64 + LINK_ENDED_SHOWN_MS;
    }

    // Every tick while the dialog's up: one whose pairing ended is closed once it's been read
    private void UpdateLinkPairingDialog()
    {
        if (linkPairCloseAt != 0 && System.Environment.TickCount64 >= linkPairCloseAt)
        {
            linkPairCloseAt = 0;
            CloseLinkPairingDialog();
        }
    }

    /// <summary>Why a pairing ended in words, for the dialog and the notice.</summary>
    private static string LinkPairReasonSaid(string? reason) =>
        Said("link.pair_reason_" + (reason is "declined-there" or "mismatch" or "closed" or "busy" or "timeout" or "unknown" or "unreachable" or "public_disabled" or "invite_expired" or "invite_invalid" or "version" or "pin" ? reason.Replace('-', '_') : "failed"));

    private void CloseLinkPairingDialog()
    {
        if (linkPairingDialog is { IsOpen: true } open)
            open.Close();
        linkPairingDialog = null;
        linkPairAwaitingPeer = null;
        linkPairView = linkPairSteer = linkPairEdit = linkPairPredict = linkPairPorts = linkPairAi = linkPairManage = null;
        linkPairEnded = null;
        linkPairCloseAt = 0;
    }
}
