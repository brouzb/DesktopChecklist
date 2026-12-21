using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DesktopChecklist.Core.Models;

namespace DesktopChecklist.Services.Interfaces
{
    public interface ITextSyncService
    {
        event Action<Dictionary<string, string>> ExternalVaultChanged;

        void UpdateSyncFolder(string folderPath);
        void SeedBoardFileMap(IDictionary<string, string> boardIdToFileName, IEnumerable<ChecklistBoardModel> boards = null);
        Dictionary<string, string> GetBoardFileMapSnapshot();
        void RegisterExternalBoard(string boardId, string fileName, ChecklistBoardModel board);
        void UpdateTrackedFileName(string boardId, string newFileName, ChecklistBoardModel board);
        void UntrackBoard(string boardId);
        Task SyncNotesAsync(IEnumerable<ChecklistBoardModel> boards);
        Task DeleteBoardFileAsync(string boardId, string fallbackTitle);
        void StopWatching();
    }
}