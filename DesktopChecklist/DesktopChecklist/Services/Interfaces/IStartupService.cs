namespace DesktopChecklist.Services.Interfaces
{
    public interface IStartupService
    {
        void ConfigureStartup(string storageFolder);
        bool IsAutostartEnabled();
        void SetAutostart(bool enabled);
    }
}