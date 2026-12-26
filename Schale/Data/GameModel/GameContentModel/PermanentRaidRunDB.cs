using System.ComponentModel.DataAnnotations;
using Schale.MX.Data;
using Schale.MX.GameLogic.DBModel;

namespace Schale.Data.GameModel
{
    /// <summary>
    /// One permanent raid run. An account keeps the run in progress and, for each stage, its best clear.
    /// </summary>
    public class PermanentRaidRunDBServer
    {
        public virtual AccountDBServer? Account { get; set; }
        public long AccountServerId { get; set; }

        [Key]
        public long ServerId { get; set; }

        public long StageId { get; set; }
        public DateTime StartDate { get; set; }
        public DateTime EndDate { get; set; }
        public bool IsClear { get; set; }
        public long Score { get; set; }
        public long ElapsedFrames { get; set; }
        public long AssistCharacterDBId { get; set; }
        public RaidBattleDBServer Battle { get; set; } = new();
        public List<RaidBossDBServer> Bosses { get; set; } = [];
        public List<long> UsedCharacterIds { get; set; } = [];
        public List<ClearDeckDB> Decks { get; set; } = [];
    }
}
