using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Schale_Server.Core;

namespace Schale_Server.Services;

/// <summary>
/// Posts of the in-game social network. Each one is the reward of a story episode; the client counts the ones without a read date on the lobby button.
/// </summary>
public class SnsPostService(ExcelTableService excels)
{
    /// <summary>Hands out the posts of every episode already cleared, which covers stories finished before posts were stored and stories unlocked by command.</summary>
    public async Task<List<SNSPostDB>> SyncWithStory(SchaleDataContext db, AccountDBServer account)
    {
        var snsByPost = excels.GetTable<SNSPostExcelT>().ToDictionary(x => x.Id, x => x.SNSInfoId);
        var owned = db.SnsPosts.Where(x => x.AccountServerId == account.ServerId).Select(x => x.PostId).ToHashSet();
        var clearedAt = db.ScenarioHistories.Where(x => x.AccountServerId == account.ServerId).ToList()
            .GroupBy(x => x.ScenarioUniqueId).ToDictionary(x => x.Key, x => x.Min(h => h.ClearDateTime));

        foreach (var reward in excels.GetTable<ScenarioModeRewardExcelT>().Where(x => x.RewardParcelType == ParcelType.SNSPost))
        {
            if (clearedAt.TryGetValue(reward.ScenarioModeRewardId, out var date) &&
                snsByPost.TryGetValue(reward.RewardParcelId, out var snsId) && owned.Add(reward.RewardParcelId))
                db.SnsPosts.Add(new SnsPostDBServer { AccountServerId = account.ServerId, SnsId = snsId, PostId = reward.RewardParcelId, ReceiveDate = date });
        }

        await db.SaveChangesAsync();
        return ToDto(db.SnsPosts.Where(x => x.AccountServerId == account.ServerId));
    }

    public async Task<List<SNSPostDB>> MarkRead(SchaleDataContext db, AccountDBServer account, long snsId)
    {
        var posts = db.SnsPosts.Where(x => x.AccountServerId == account.ServerId && x.SnsId == snsId).ToList();
        if (posts.Count == 0)
            throw new WebAPIException(WebAPIErrorCode.SNSPostNotExistToRead);

        var now = account.GameSettings.ServerDateTime();
        foreach (var post in posts)
            post.ReadDate ??= now;

        await db.SaveChangesAsync();
        return ToDto(posts);
    }

    public static List<SNSPostDB> ToDto(IEnumerable<SnsPostDBServer> posts) =>
        posts.OrderBy(x => x.PostId)
            .Select(x => new SNSPostDB { SNSId = x.SnsId, PostId = x.PostId, ReceiveDate = x.ReceiveDate, ReadDate = x.ReadDate })
            .ToList();
}
