using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;

namespace Schale_Server.Services;

// Date-limited newbie recruitments (the "Special 3★ Fest Student Selective" banner) have no usable period in the client's
// tables: the client hides them unless the server names them for the account, with that account's own start and end.
public static class AccountLimitedGachaService
{
    private const int DayResetHour = 4;

    // Same test as the client's GachaService.IsAccountLimitedGacha.
    public static bool IsAccountLimited(ShopRecruitExcelT r) =>
        r.CategoryType == ShopCategoryType.SelectPickupFesGacha && r.IsOverrideSalePeriodTo && r.IsNewbie;

    // The window opens the first time the account logs in while the recruitment is on sale and lasts SalePeriodDayParameter
    // full game days after the opening one. New windows are recorded in `starts`; the caller saves them.
    public static List<AccountLimitedGachaDB> GetWindows(
        IEnumerable<ShopRecruitExcelT> recruits, IDictionary<long, DateTime> starts, DateTime now, out bool opened)
    {
        opened = false;
        var windows = new List<AccountLimitedGachaDB>();
        foreach (var r in recruits.Where(r => !r.IsLegacy && IsAccountLimited(r)))
        {
            if (DateTime.TryParse(r.SalePeriodFrom, out var from) && now < from) continue;
            if (DateTime.TryParse(r.SalePeriodTo, out var to) && now > to) continue;

            if (!starts.TryGetValue(r.Id, out var start))
            {
                starts[r.Id] = start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second);
                opened = true;
            }

            var gameDay = start.AddHours(-DayResetHour).Date.AddHours(DayResetHour);
            var end = gameDay.AddDays(r.SalePeriodDayParameter + 1).AddSeconds(-1);
            if (now <= end)
                windows.Add(new AccountLimitedGachaDB { Id = r.Id, StartDate = start, EndDate = end });
        }
        return windows;
    }

    public static List<AccountLimitedGachaDB> GetWindows(AccountDBServer account, IEnumerable<ShopRecruitExcelT> recruits, out bool opened)
        => GetWindows(recruits, account.ContentInfo.AccountLimitedGachaStarts ??= [], account.GameSettings.ServerDateTime(), out opened);
}
