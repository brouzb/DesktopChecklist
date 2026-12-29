using System.Windows;
using DesktopChecklist.ViewModels;

namespace DesktopChecklist.Views
{
    public interface IBoardHost
    {
        ChecklistBoardViewModel BoardViewModel { get; }
        bool IsHostReady { get; }
        double ActualCardWidth { get; }
        double ActualCardHeight { get; }
        Point GetPositionDip();
        void ApplyPositionDip(double x, double y);
        void CommitPositionSilently(double x, double y);
        double MeasureNaturalCollapsedWidth();
        void RefreshSizeForSnap();
        void BringToFrontInLayer();
        double GetExpectedTotalHeight();
        void PrepareExpandAnimation(
            bool isExpanding,
            double targetCollapsedWidth,
            double maxBodyHeightBudget,
            out double startWidth,
            out double targetWidth,
            out double startBodyClipHeight,
            out double targetBodyClipHeight,
            out double targetTotalHeight);
        void ApplyExpandAnimationFrame(double cardWidth, double bodyClipHeight, double bodyOpacity);
        void FinishExpandAnimation(bool isExpanded);
    }
}