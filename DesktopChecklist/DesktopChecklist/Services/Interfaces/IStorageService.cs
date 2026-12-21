using System.Collections.Generic;
using System.Threading.Tasks;
using DesktopChecklist.Core.Models;

namespace DesktopChecklist.Services.Interfaces
{
    public interface IStorageService
    {
        string StorageFolder { get; }
        string BackupFilePath { get; }
        bool HasConfiguredFolder { get; }
        IReadOnlyDictionary<string, string> LastLoadedBoardFileNames { get; }
        bool LastLoadMigratedFromJson { get; }

        void SetStorageFolder(string folderPath);
        Task<AppStateModel> LoadStateAsync();
        Task<AppStateModel> LoadStateFromFolderAsync(string folderPath);
        Task<Dictionary<string, ChecklistBoardModel>> ScanTxtFilesInFolderAsync(string folderPath);
        Task SaveStateAsync(AppStateModel state);
    }
}