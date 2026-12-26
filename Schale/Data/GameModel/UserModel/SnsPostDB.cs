using System.ComponentModel.DataAnnotations;

namespace Schale.Data.GameModel
{
    public class SnsPostDBServer
    {
        public virtual AccountDBServer? Account { get; set; }
        public long AccountServerId { get; set; }

        [Key]
        public long ServerId { get; set; }

        public long SnsId { get; set; }
        public long PostId { get; set; }
        public DateTime ReceiveDate { get; set; }
        public DateTime? ReadDate { get; set; }
    }
}
