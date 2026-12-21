using System.Text.Json.Serialization;

namespace DesktopChecklist.Core.Models
{
    public class TaskItemModel
    {
        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;

        [JsonPropertyName("isDone")]
        public bool IsDone { get; set; }
    }
}
