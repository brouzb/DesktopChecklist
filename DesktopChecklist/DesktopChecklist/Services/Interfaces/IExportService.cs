using System.Threading.Tasks;
using DesktopChecklist.Core.Models;

namespace DesktopChecklist.Services.Interfaces
{
    public interface IExportService
    {
        Task<string> ExportBoardWithDialogAsync(ChecklistBoardModel board);
        Task<string> ExportBoardToDesktopAsync(ChecklistBoardModel board);
    }
}
