namespace Hex.Module.Link;

internal sealed partial class LinkController
{
    private void LinkWorkspaceAdvertised(HexLinkWorkspace previous, HexLinkWorkspace current)
    {
        if (!HexLinkPeer.SameWorkspace(previous, current))
        {
            linkDirty = true;
            link?.WorkspaceMoved();
        }
    }

    private async Task LinkPrepareSharedWorkspace(HexLinkPeer peer)
    {
        bool refreshed = await TryRefreshLinkWorkspace(peer).ConfigureAwait(false);
        if (refreshed)
            await LinkRecoverProvisionedAuthority(peer).ConfigureAwait(false);
        PostLink(() =>
        {
            if (peer.IsClosed || LinkPeerOf(peer.Device.Id) != peer || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.View))
                return;
            if (refreshed)
            {
                LinkLearnAuthority(peer);
                LinkPinSyncedFolders(peer, start: false);
            }
            LinkSyncResume(peer);
            if (refreshed)
                LinkSyncStartSharedFolders(peer);
        });
    }

    private async Task<bool> TryRefreshLinkWorkspace(HexLinkPeer peer)
    {
        try
        {
            await peer.RefreshWorkspace(linkCancel?.Token ?? CancellationToken.None).ConfigureAwait(false);
            return HexLinkAllowed.Has(peer.Granted, HexLinkRights.View);
        }
        catch (Exception error) when (error is HexLinkException or IOException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            return false;
        }
    }
}
