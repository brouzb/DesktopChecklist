using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace DesktopChecklist.Core.Models
{
    public class ChecklistBoardModel
    {
        [JsonPropertyName("Id")]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        [JsonPropertyName("Title")]
        public string Title { get; set; } = "Note";

        [JsonPropertyName("X")]
        public double X { get; set; } = 50;

        [JsonPropertyName("Y")]
        public double Y { get; set; } = 90;

        [JsonPropertyName("Width")]
        public double Width { get; set; } = 320;

        [JsonPropertyName("Height")]
        public double Height { get; set; } = 360;

        [JsonPropertyName("IsExpanded")]
        public bool IsExpanded { get; set; } = true;
        public bool IsMiniCollapsed { get; set; }

        [JsonPropertyName("IsChecklistMode")]
        public bool IsChecklistMode { get; set; } = false;

        [JsonPropertyName("IsPinnedOnTop")]
        public bool IsPinnedOnTop { get; set; } = false;

        [JsonPropertyName("NoteContent")]
        public string NoteContent { get; set; } = string.Empty;

        [JsonPropertyName("BoardColor")]
        public string BoardColor { get; set; } = "DEFAULT_GLASS";

        [JsonPropertyName("IsBold")]
        public bool IsBold { get; set; } = true;

        [JsonPropertyName("TextDirection")]
        public string TextDirection { get; set; } = "RTL";

        [JsonPropertyName("FontSize")]
        public double FontSize { get; set; } = 15;

        [JsonPropertyName("SnapGroupId")]
        public string SnapGroupId { get; set; } = string.Empty;

        [JsonPropertyName("SnapOrder")]
        public int SnapOrder { get; set; } = 0;

        [JsonPropertyName("Tasks")]
        public List<TaskItemModel> Tasks { get; set; } = new List<TaskItemModel>();
    }
}