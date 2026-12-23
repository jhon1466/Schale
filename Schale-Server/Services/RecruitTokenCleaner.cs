using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using BlueArchiveAPI.Services;

namespace Schale_Server.Services;

// The client lists a special recruitment (Start Dash, Selective...) whenever the account holds its invisible token, even after
// the sale has ended. Granting the whole inventory hands out every token, which leaves finished banners in the list for good.
public static class RecruitTokenCleaner
{
    private const int NewbieDays = 28; // ConstNewbieContentExcel.NewbieGachaCheckDays

    public static long BulkCount(ItemExcelT x) => x.StackableMax - 100 <= 0 ? 1 : x.StackableMax / 2;

    // Tokens none of whose banners the account could see without holding the token.
    public static HashSet<long> ClosedTokens(IEnumerable<ShopRecruitExcelT> recruits, DateTime now, DateTime accountCreated)
    {
        bool Open(ShopRecruitExcelT r)
        {
            var hasFrom = DateTime.TryParse(r.SalePeriodFrom, out var from);
            if (hasFrom && now < from) return false;
            if (DateTime.TryParse(r.SalePeriodTo, out var to) && now > to) return false;
            if (!r.IsNewbie) return true;
            var start = hasFrom && from > accountCreated ? from : accountCreated;
            return now < start.AddDays(NewbieDays);
        }

        return recruits.Where(r => r.DirectPayInvisibleTokenId > 0)
            .GroupBy(r => r.DirectPayInvisibleTokenId)
            .Where(g => !g.Any(Open))
            .Select(g => g.Key)
            .ToHashSet();
    }

    // Only stacks still holding exactly the bulk amount go; a token obtained any other way comes one at a time and stays.
    public static int RemoveStale(SchaleDataContext db, AccountDBServer account, ExcelTableService excel)
    {
        var closed = ClosedTokens(excel.GetTable<ShopRecruitExcelT>(), account.GameSettings.ServerDateTime(), account.CreateDate);
        var bulk = excel.GetTable<ItemExcelT>().Where(x => closed.Contains(x.Id)).ToDictionary(x => x.Id, BulkCount);
        var ids = bulk.Keys.ToList();
        var stale = db.Items.Where(x => x.AccountServerId == account.ServerId && ids.Contains(x.UniqueId)).AsEnumerable()
            .Where(x => x.StackCount > 1 && x.StackCount == bulk[x.UniqueId]).ToList();
        db.Items.RemoveRange(stale);
        return stale.Count;
    }
}
