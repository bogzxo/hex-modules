namespace Hex.Core;

internal static class HexLinkAgentChildExtensions
{
    public static IEnumerable<HexAgentApprovalStatus> NewApprovals(this HexLinkAgentChild child, HexLinkRow row)
    {
        if (row.Id != child.Address.Chat || row.StarterReceipt != child.Address.Receipt)
            yield break;

        child.Reported.IntersectWith(row.Approvals);
        foreach (HexAgentApprovalStatus approval in row.Approvals)
            if (child.Reported.Add(approval))
                yield return approval;
    }
}
