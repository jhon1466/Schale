namespace Schale.MX.GameLogic.DBModel
{
    public class StreakRecordDB
    {
        public long SeasonId { get; set; }
        public int Step { get; set; }
        public int Day { get; set; }
        public int PeakStreakStep { get; set; }
        public int PeakStreakDay { get; set; }
        public int FreeRewardStep { get; set; }
        public int FreeRewardDay { get; set; }
        public int PurchaseRewardStep { get; set; }
        public int PurchaseRewardDay { get; set; }
        public long? ProductId { get; set; }
        public int AbsentDay { get; set; }
    }

    public class AttendanceSeasonRecordDB
    {
        public long SeasonRecordId { get; set; }
        public int CurrentDay { get; set; }
        public int ReceivedRewardDay { get; set; }
    }
}
