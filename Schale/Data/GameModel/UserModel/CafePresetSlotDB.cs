using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;

namespace Schale.Data.GameModel
{
    // One saved cafe design. A slot nobody has used has no row.
    public class CafePresetSlotDBServer
    {
        [Key]
        public long ServerId { get; set; }

        [JsonIgnore]
        public virtual AccountDBServer? Account { get; set; }

        [JsonIgnore]
        public long AccountServerId { get; set; }

        public CafePresetType PresetType { get; set; }
        public int SlotId { get; set; }
        public string PresetName { get; set; } = string.Empty;
        public List<CafePresetPiece> Pieces { get; set; } = [];
    }

    public class CafePresetPiece
    {
        public long FurnitureId { get; set; }
        public FurnitureLocation Location { get; set; }
        public float PositionX { get; set; }
        public float PositionY { get; set; }
        public float Rotation { get; set; }
    }
}
