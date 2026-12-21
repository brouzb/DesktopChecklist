using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace DesktopChecklist.Core.Models
{
    public class AppStateModel
    {
        [JsonPropertyName("Boards")]
        public List<ChecklistBoardModel> Boards { get; set; } = new List<ChecklistBoardModel>();

        [JsonPropertyName("IsHidden")]
        public bool IsHidden { get; set; }

        [JsonPropertyName("UseLiquidGlass")]
        public bool UseLiquidGlass { get; set; } = true;

        [JsonPropertyName("IsPersianDate")]
        public bool IsPersianDate { get; set; }

        [JsonPropertyName("ControlBarX")]
        public double ControlBarX { get; set; } = 30;

        [JsonPropertyName("ControlBarY")]
        public double ControlBarY { get; set; } = 25;

        [JsonPropertyName("FontSize")]
        public double FontSize { get; set; } = 15;
    }
}
