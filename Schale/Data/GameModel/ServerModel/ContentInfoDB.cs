using System.Text.Json;
using System.Text.Json.Serialization;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;

namespace Schale.Data.GameModel
{
    public class ContentInfoDB
    {
        // Rows written before one of these blocks existed come back without the key at all, and the column is serialised with WhenWritingNull so a null block never gets written back either. Login sync dereferences them unguarded, so they have to default to something.
        public RaidDataInfo RaidDataInfo { get; set; } = new();
        public TimeAttackDungeonDataInfo TimeAttackDungeonDataInfo { get; set; } = new();
        public EliminateRaidDataInfo EliminateRaidDataInfo { get; set; } = new();
        public ArenaDataInfo ArenaDataInfo { get; set; } = new();
        public MultiFloorRaidDataInfo MultiFloorRaidDataInfo { get; set; } = new();

        // EventContentId -> claimed EventContentStageTotalRewardExcel row ids. Lives in the ContentInfo JSON column so no schema change is needed.
        public Dictionary<long, List<long>> ReceivedEventStageTotalRewards { get; set; } = [];

        public OptionDB Option { get; set; } = new();
        public List<CraftPresetSlotDB> CraftPresets { get; set; } = [];
        public List<ShiftingCraftInfoDB> ShiftingCrafts { get; set; } = [];
        public FriendIdCardDB IdCard { get; set; } = new();
        public List<long> FriendIds { get; set; } = [];
        public List<long> SentRequestFriendIds { get; set; } = [];
        public List<long> ReceivedRequestFriendIds { get; set; } = [];
        public List<long> BlockedUserIds { get; set; } = [];
        public List<FieldSnapshot> FieldSeasons { get; set; } = [];
        public Dictionary<long, Dictionary<long, long>> PickupSelections { get; set; } = [];
        public Dictionary<long, long> RecruitMileageCounts { get; set; } = [];

        // ShopRecruit id -> when this account's own window for it opened
        public Dictionary<long, DateTime>? AccountLimitedGachaStarts { get; set; } = [];
        public Dictionary<long, StreakRecordProgress> StreakRecords { get; set; } = [];
        public Dictionary<long, SeasonRecordProgress> SeasonRecords { get; set; } = [];
    }

    public class StreakRecordProgress
    {
        public long SeasonId { get; set; }
        public int Step { get; set; } = 1;
        public int Day { get; set; } = 1;
        public int PeakStreakStep { get; set; } = 1;
        public int PeakStreakDay { get; set; } = 1;
        public int FreeRewardStep { get; set; } = 1;
        public int FreeRewardDay { get; set; } = 0;
        public int PurchaseRewardStep { get; set; } = 1;
        public int PurchaseRewardDay { get; set; } = 0;
        [JsonConverter(typeof(LenientStreakProductIdConverter))]
        public long? ProductId { get; set; }
        public int AbsentDay { get; set; } = 0;
        public DateTime? LastAttendedDate { get; set; }
    }

    public class SeasonRecordProgress
    {
        public long SeasonRecordId { get; set; }
        public int CurrentDay { get; set; } = 1;
        public int ReceivedRewardDay { get; set; } = 0;
        public DateTime? LastAttendedDate { get; set; }
    }

    public class RaidDataInfo
    {
        public long SeasonId { get; set; } = 1;
        public long CurrentRaidUniqueId { get; set; }
        public long TimeBonus { get; set; }
        public Difficulty CurrentDifficulty { get; set; }
        public long BestRankingPoint { get; set; } = 0;
        public long TotalRankingPoint { get; set; } = 0;
    }

    public class EliminateRaidDataInfo : RaidDataInfo
    {
        public Dictionary<int, int> SweepPointByRaidUniqueId { get; set; } = [];

        // Last season the calendar put the account on. A season picked by hand stays until the calendar moves past this one.
        public long CalendarSeasonId { get; set; }
    }

    public class TimeAttackDungeonDataInfo
    {
        public long SeasonId { get; set; } = 1;
        public long SeasonBestRecord { get; set; } = 0;
    }

    public class ArenaDataInfo
    {
        public long SeasonId { get; set; } = 1;
        public long CumulativeTimeReward { get; set; }
        public DateTime? TimeRewardLastUpdateTime { get; set; }
        public DateTime? LastDailyRewardClaimTime { get; set; }
        public DateTime? BattleEnterActiveTime { get; set; }
    }

    public class MultiFloorRaidDataInfo
    {
        public long SeasonId { get; set; } = 1;
    }

    internal sealed class LenientStreakProductIdConverter : JsonConverter<long?>
    {
        public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var num))
                return num;
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (string.IsNullOrWhiteSpace(s))
                    return null;
                if (long.TryParse(s, out var parsed))
                    return parsed;
                // Legacy string SKU written before ProductId was fixed to long?: sentinel -1 triggers auto-heal in DailyRecordAttendanceService.
                return -1;
            }
            return null;
        }

        public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
        {
            if (value.HasValue)
                writer.WriteNumberValue(value.Value);
            else
                writer.WriteNullValue();
        }
    }
}


