using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopChecklist.Views
{
    public static class CardSnapManager
    {
        private const double StackGap = 4.0;
        private const double DefaultCollapsedHeight = 42.0;
        private const double SnapAttachX = 56.0;
        private const double SnapAttachY = 34.0;
        private const double DetachX = 68.0;
        private const double DetachY = 50.0;
        private const double MinSyncedWidth = 140.0;
        private const double MaxSyncedWidth = 420.0;
        private const double AnimationDurationMs = 190.0;

        private sealed class ActiveAnim
        {
            public IBoardHost Host;
            public double StartX, StartY;
            public double TargetX, TargetY;
            public long StartTicks;
            public bool CommitOnEnd;
        }

        private static readonly List<IBoardHost> _hosts = new();
        private static readonly Dictionary<IBoardHost, ActiveAnim> _animations = new();
        private static bool _isRenderingHooked;
        private static DispatcherTimer _startupTimer;

        private static IBoardHost _draggedHost;
        private static string _previewGroupId;
        private static IBoardHost _previewStandalone;
        private static int _previewIndex = -1;
        private static double _previewAnchorX;
        private static double _previewAnchorY;
        private static long _lastMoveTick;

        public static void Register(IBoardHost host)
        {
            if (host == null) return;
            if (!_hosts.Contains(host))
                _hosts.Add(host);

            ScheduleStartupSync();
        }

        public static void Unregister(IBoardHost host, bool reflowGroup)
        {
            if (host == null) return;
            CancelAnimation(host);

            if (ReferenceEquals(_draggedHost, host))
                ResetDragState();

            string groupId = host.BoardViewModel?.SnapGroupId;
            _hosts.Remove(host);

            if (reflowGroup && !string.IsNullOrEmpty(groupId))
            {
                ReflowExistingGroup(groupId, excluded: null, gapIndex: -1, gapHeight: 0, animate: true, commit: true);
            }
        }

        public static void DetachFromGroup(IBoardHost host, bool animateRemaining)
        {
            if (host == null) return;
            string groupId = host.BoardViewModel.SnapGroupId;
            if (string.IsNullOrEmpty(groupId)) return;

            host.BoardViewModel.SnapGroupId = string.Empty;
            host.BoardViewModel.SnapOrder = 0;
            SetCardSyncedWidth(host, double.NaN);

            ReflowExistingGroup(groupId, excluded: null, gapIndex: -1, gapHeight: 0, animate: animateRemaining, commit: true);
            host.BoardViewModel.NotifyDataChanged();
        }

        public static void OnCardCollapsed(IBoardHost host)
        {
            if (host == null || host.BoardViewModel.IsExpanded) return;
            string groupId = host.BoardViewModel.SnapGroupId;
            if (!string.IsNullOrEmpty(groupId))
            {
                ReflowExistingGroup(groupId, excluded: null, gapIndex: -1, gapHeight: 0, animate: true, commit: true);
            }
        }

        public static void OnCardTitleChanged(IBoardHost host)
        {
            if (host == null || host.BoardViewModel.IsExpanded) return;
            string groupId = host.BoardViewModel.SnapGroupId;
            if (!string.IsNullOrEmpty(groupId))
            {
                ReflowExistingGroup(groupId, excluded: null, gapIndex: -1, gapHeight: 0, animate: true, commit: false);
            }
        }

        public static void OnDragStart(IBoardHost dragged)
        {
            if (dragged == null) return;
            CancelAnimation(dragged);
            ResetDragState();

            if (dragged.BoardViewModel.IsExpanded)
            {
                if (!string.IsNullOrEmpty(dragged.BoardViewModel.SnapGroupId))
                    DetachFromGroup(dragged, animateRemaining: true);
                return;
            }

            _draggedHost = dragged;
            string gid = dragged.BoardViewModel.SnapGroupId;
            if (!string.IsNullOrEmpty(gid))
            {
                var members = GetGroupMembers(gid);
                if (members.Count >= 2)
                {
                    var anchorPos = members[0].GetPositionDip();
                    _previewGroupId = gid;
                    _previewAnchorX = anchorPos.X;
                    _previewAnchorY = anchorPos.Y;
                    _previewIndex = Math.Max(0, members.IndexOf(dragged));
                }
                else
                {
                    dragged.BoardViewModel.SnapGroupId = string.Empty;
                    dragged.BoardViewModel.SnapOrder = 0;
                    SetCardSyncedWidth(dragged, double.NaN);
                }
            }
        }

        public static void OnDragMove(IBoardHost dragged)
        {
            if (!ReferenceEquals(_draggedHost, dragged) || dragged.BoardViewModel.IsExpanded) return;

            long now = DesktopChecklist.Core.Helpers.Compat.TickCount64;
            if (now - _lastMoveTick < 16) return;
            _lastMoveTick = now;

            var dragPos = dragged.GetPositionDip();
            double dh = GetCollapsedHeight(dragged);
            double dw = Math.Max(120, dragged.ActualCardWidth);
            double dragCenterY = dragPos.Y + dh * 0.5;

            if (!string.IsNullOrEmpty(_previewGroupId))
            {
                var others = GetGroupMembers(_previewGroupId, excluded: dragged);
                if (others.Count == 0)
                {
                    _previewGroupId = null;
                    _previewIndex = -1;
                }
                else
                {
                    double groupWidth = Math.Max(120, others[0].ActualCardWidth);
                    double totalHeight = ComputeStackHeight(others) + dh + StackGap;

                    bool nearX = IsHorizontallyAligned(dragPos.X, dw, _previewAnchorX, groupWidth, DetachX, 0.35);
                    bool nearY = dragPos.Y >= (_previewAnchorY - dh - DetachY) &&
                                 dragPos.Y <= (_previewAnchorY + totalHeight + DetachY);

                    if (nearX && nearY)
                    {
                        int newIdx = ComputeInsertionIndex(others, _previewAnchorY, dragCenterY);
                        if (newIdx != _previewIndex)
                        {
                            _previewIndex = newIdx;
                            AnimateGroupSlots(others, _previewAnchorX, _previewAnchorY, gapIndex: newIdx, gapHeight: dh, commit: false);
                        }
                        return;
                    }
                    else
                    {
                        string leftGroupId = _previewGroupId;
                        _previewGroupId = null;
                        _previewIndex = -1;

                        if (dragged.BoardViewModel.SnapGroupId == leftGroupId)
                        {
                            dragged.BoardViewModel.SnapGroupId = string.Empty;
                            dragged.BoardViewModel.SnapOrder = 0;
                            SetCardSyncedWidth(dragged, double.NaN);
                        }

                        ReflowExistingGroup(leftGroupId, excluded: dragged, gapIndex: -1, gapHeight: 0, animate: true, commit: true,
                                            overrideAnchorX: _previewAnchorX, overrideAnchorY: _previewAnchorY);
                    }
                }
            }

            bool isPinned = dragged.BoardViewModel.IsPinnedOnTop;
            var candidates = _hosts
                .Where(h => !ReferenceEquals(h, dragged) &&
                            h.IsHostReady &&
                            !h.BoardViewModel.IsExpanded &&
                            h.BoardViewModel.IsPinnedOnTop == isPinned)
                .ToList();

            string bestGroup = null;
            double bestGroupDist = double.MaxValue;
            double bestGroupX = 0, bestGroupY = 0;
            int bestGroupIdx = -1;

            var groupIds = candidates
                .Select(h => h.BoardViewModel.SnapGroupId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Distinct()
                .ToList();

            foreach (string gid in groupIds)
            {
                var members = GetGroupMembers(gid, excluded: dragged);
                if (members.Count == 0) continue;

                var topPos = GetTargetOrCurrentPosition(members[0]);
                double gw = Math.Max(120, members[0].ActualCardWidth);
                double gh = ComputeStackHeight(members);

                bool nearX = IsHorizontallyAligned(dragPos.X, dw, topPos.X, gw, SnapAttachX, 0.45);
                bool nearY = dragPos.Y >= (topPos.Y - dh - SnapAttachY) &&
                             dragPos.Y <= (topPos.Y + gh + SnapAttachY);

                if (nearX && nearY)
                {
                    double dist = Math.Abs(dragPos.X - topPos.X) +
                                  Math.Abs(dragCenterY - (topPos.Y + gh * 0.5)) * 0.25;
                    if (dist < bestGroupDist)
                    {
                        bestGroupDist = dist;
                        bestGroup = gid;
                        bestGroupX = topPos.X;
                        bestGroupY = topPos.Y;
                        bestGroupIdx = ComputeInsertionIndex(members, topPos.Y, dragCenterY);
                    }
                }
            }

            if (bestGroup != null)
            {
                _previewStandalone = null;
                _previewGroupId = bestGroup;
                _previewAnchorX = bestGroupX;
                _previewAnchorY = bestGroupY;
                _previewIndex = bestGroupIdx;

                var members = GetGroupMembers(bestGroup, excluded: dragged);
                AnimateGroupSlots(members, _previewAnchorX, _previewAnchorY, gapIndex: _previewIndex, gapHeight: dh, commit: false);
                return;
            }

            IBoardHost bestSolo = null;
            double bestSoloDist = double.MaxValue;
            int bestSoloIdx = 1;

            foreach (var solo in candidates.Where(h => string.IsNullOrEmpty(h.BoardViewModel.SnapGroupId)))
            {
                var pos = GetTargetOrCurrentPosition(solo);
                double sw = Math.Max(120, solo.ActualCardWidth);
                double sh = GetCollapsedHeight(solo);

                bool nearX = IsHorizontallyAligned(dragPos.X, dw, pos.X, sw, SnapAttachX, 0.45);
                bool nearY = dragPos.Y >= (pos.Y - dh - SnapAttachY) &&
                             dragPos.Y <= (pos.Y + sh + SnapAttachY);

                if (nearX && nearY)
                {
                    double soloCenterY = pos.Y + sh * 0.5;
                    double dist = Math.Abs(dragPos.X - pos.X) + Math.Abs(dragCenterY - soloCenterY);
                    if (dist < bestSoloDist)
                    {
                        bestSoloDist = dist;
                        bestSolo = solo;
                        bestSoloIdx = dragCenterY < soloCenterY ? 0 : 1;
                    }
                }
            }

            _previewStandalone = bestSolo;
            _previewIndex = bestSolo != null ? bestSoloIdx : -1;
        }

        public static bool OnDragEnd(IBoardHost dragged)
        {
            if (!ReferenceEquals(_draggedHost, dragged))
            {
                ResetDragState();
                return false;
            }

            bool snapped = false;
            try
            {
                if (!dragged.BoardViewModel.IsExpanded)
                {
                    if (!string.IsNullOrEmpty(_previewGroupId))
                    {
                        string gid = _previewGroupId;
                        var others = GetGroupMembers(gid, excluded: dragged);
                        int insertIdx = DesktopChecklist.Core.Helpers.Compat.Clamp(_previewIndex, 0, others.Count);

                        dragged.BoardViewModel.SnapGroupId = gid;
                        others.Insert(insertIdx, dragged);

                        for (int i = 0; i < others.Count; i++)
                            others[i].BoardViewModel.SnapOrder = i;

                        double syncedWidth = SyncGroupWidths(others);
                        var clampedAnchor = ClampStackAnchor(_previewAnchorX, _previewAnchorY, syncedWidth, ComputeStackHeight(others));
                        AnimateGroupSlots(others, clampedAnchor.X, clampedAnchor.Y, gapIndex: -1, gapHeight: 0, commit: true);
                        snapped = true;
                    }
                    else if (_previewStandalone != null && _hosts.Contains(_previewStandalone))
                    {
                        var target = _previewStandalone;
                        var targetPos = GetTargetOrCurrentPosition(target);
                        double dh = GetCollapsedHeight(dragged);

                        string newGid = Guid.NewGuid().ToString("N");
                        var pair = _previewIndex == 0
                            ? new List<IBoardHost> { dragged, target }
                            : new List<IBoardHost> { target, dragged };

                        for (int i = 0; i < pair.Count; i++)
                        {
                            pair[i].BoardViewModel.SnapGroupId = newGid;
                            pair[i].BoardViewModel.SnapOrder = i;
                        }

                        double desiredY = _previewIndex == 0 ? targetPos.Y - dh - StackGap : targetPos.Y;
                        double syncedWidth = SyncGroupWidths(pair);
                        var clampedAnchor = ClampStackAnchor(targetPos.X, desiredY, syncedWidth, ComputeStackHeight(pair));
                        AnimateGroupSlots(pair, clampedAnchor.X, clampedAnchor.Y, gapIndex: -1, gapHeight: 0, commit: true);
                        snapped = true;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(dragged.BoardViewModel.SnapGroupId))
                        {
                            string oldGid = dragged.BoardViewModel.SnapGroupId;
                            dragged.BoardViewModel.SnapGroupId = string.Empty;
                            dragged.BoardViewModel.SnapOrder = 0;
                            ReflowExistingGroup(oldGid, excluded: null, gapIndex: -1, gapHeight: 0, animate: true, commit: true);
                        }
                        SetCardSyncedWidth(dragged, double.NaN);
                    }
                }
            }
            finally
            {
                ResetDragState();
            }

            return snapped;
        }

        private static void ResetDragState()
        {
            _draggedHost = null;
            _previewGroupId = null;
            _previewStandalone = null;
            _previewIndex = -1;
        }

        private static void ScheduleStartupSync()
        {
            if (_startupTimer == null)
            {
                _startupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
                _startupTimer.Tick += (s, e) =>
                {
                    _startupTimer.Stop();
                    RunStartupSync();
                };
            }
            _startupTimer.Stop();
            _startupTimer.Start();
        }

        private static void RunStartupSync()
        {
            var ready = _hosts.Where(h => h.IsHostReady).ToList();
            if (ready.Count < 2) return;

            var existingGroups = ready
                .Select(h => h.BoardViewModel.SnapGroupId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Distinct()
                .ToList();

            foreach (string gid in existingGroups)
            {
                ReflowExistingGroup(gid, excluded: null, gapIndex: -1, gapHeight: 0, animate: false, commit: true);
            }

            bool createdAny = false;
            foreach (bool pinnedFlag in new[] { false, true })
            {
                var ungrouped = ready
                    .Where(h => !h.BoardViewModel.IsExpanded &&
                                h.BoardViewModel.IsPinnedOnTop == pinnedFlag &&
                                string.IsNullOrEmpty(h.BoardViewModel.SnapGroupId))
                    .OrderBy(h => h.GetPositionDip().Y)
                    .ToList();

                var visited = new HashSet<IBoardHost>();
                for (int i = 0; i < ungrouped.Count; i++)
                {
                    var head = ungrouped[i];
                    if (visited.Contains(head)) continue;

                    var chain = new List<IBoardHost> { head };
                    visited.Add(head);

                    var headPos = head.GetPositionDip();
                    double curY = headPos.Y;
                    double curH = GetCollapsedHeight(head);

                    for (int j = i + 1; j < ungrouped.Count; j++)
                    {
                        var cand = ungrouped[j];
                        if (visited.Contains(cand)) continue;

                        var candPos = cand.GetPositionDip();
                        double gap = candPos.Y - (curY + curH);
                        if (Math.Abs(candPos.X - headPos.X) <= 36.0 && gap >= -10.0 && gap <= 16.0)
                        {
                            chain.Add(cand);
                            visited.Add(cand);
                            curY = candPos.Y;
                            curH = GetCollapsedHeight(cand);
                        }
                    }

                    if (chain.Count >= 2)
                    {
                        string newGid = Guid.NewGuid().ToString("N");
                        for (int k = 0; k < chain.Count; k++)
                        {
                            chain[k].BoardViewModel.SnapGroupId = newGid;
                            chain[k].BoardViewModel.SnapOrder = k;
                        }
                        double syncedW = SyncGroupWidths(chain);
                        var anchor = ClampStackAnchor(headPos.X, headPos.Y, syncedW, ComputeStackHeight(chain));
                        SnapGroupSlotsImmediate(chain, anchor.X, anchor.Y, commit: true);
                        createdAny = true;
                    }
                }
            }

            if (createdAny)
                ready[0].BoardViewModel.NotifyDataChanged();
        }

        private static void ReflowExistingGroup(
            string groupId,
            IBoardHost excluded,
            int gapIndex,
            double gapHeight,
            bool animate,
            bool commit,
            double? overrideAnchorX = null,
            double? overrideAnchorY = null)
        {
            var members = GetGroupMembers(groupId, excluded);
            if (members.Count == 0) return;

            if (members.Count == 1 && gapIndex < 0)
            {
                var lone = members[0];
                lone.BoardViewModel.SnapGroupId = string.Empty;
                lone.BoardViewModel.SnapOrder = 0;
                SetCardSyncedWidth(lone, double.NaN);

                if (overrideAnchorX.HasValue && overrideAnchorY.HasValue)
                {
                    if (animate)
                        StartAnimation(lone, overrideAnchorX.Value, overrideAnchorY.Value, commit);
                    else
                    {
                        lone.ApplyPositionDip(overrideAnchorX.Value, overrideAnchorY.Value);
                        if (commit) lone.CommitPositionSilently(overrideAnchorX.Value, overrideAnchorY.Value);
                    }
                }
                else if (commit)
                {
                    lone.BoardViewModel.NotifyDataChanged();
                }
                return;
            }

            for (int i = 0; i < members.Count; i++)
                members[i].BoardViewModel.SnapOrder = i;

            double syncedW = SyncGroupWidths(members);
            var firstPos = GetTargetOrCurrentPosition(members[0]);
            double anchorX = overrideAnchorX ?? firstPos.X;
            double anchorY = overrideAnchorY ?? firstPos.Y;

            double totalH = ComputeStackHeight(members) + (gapIndex >= 0 ? gapHeight + StackGap : 0);
            var clamped = ClampStackAnchor(anchorX, anchorY, syncedW, totalH);

            if (animate)
                AnimateGroupSlots(members, clamped.X, clamped.Y, gapIndex, gapHeight, commit);
            else
                SnapGroupSlotsImmediate(members, clamped.X, clamped.Y, commit);
        }

        private static List<IBoardHost> GetGroupMembers(string groupId, IBoardHost excluded = null)
        {
            return _hosts
                .Where(h => !ReferenceEquals(h, excluded) &&
                            h.IsHostReady &&
                            string.Equals(h.BoardViewModel.SnapGroupId, groupId, StringComparison.Ordinal))
                .OrderBy(h => h.BoardViewModel.SnapOrder)
                .ThenBy(h => h.GetPositionDip().Y)
                .ToList();
        }

        private static double SyncGroupWidths(List<IBoardHost> members)
        {
            double maxW = MinSyncedWidth;
            foreach (var h in members)
            {
                if (!h.BoardViewModel.IsExpanded)
                {
                    double nat = h.MeasureNaturalCollapsedWidth();
                    if (nat > maxW) maxW = nat;
                }
            }
            double targetW = DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Ceiling(maxW), MinSyncedWidth, MaxSyncedWidth);
            foreach (var h in members)
                SetCardSyncedWidth(h, targetW);
            return targetW;
        }

        private static void SetCardSyncedWidth(IBoardHost host, double width)
        {
            var vm = host.BoardViewModel;
            bool same = (double.IsNaN(vm.CollapsedSyncedWidth) && double.IsNaN(width)) ||
                        (!double.IsNaN(vm.CollapsedSyncedWidth) && !double.IsNaN(width) && Math.Abs(vm.CollapsedSyncedWidth - width) < 0.5);
            if (!same)
            {
                vm.CollapsedSyncedWidth = width;
                if (!vm.IsExpanded)
                    host.RefreshSizeForSnap();
            }
        }

        private static void AnimateGroupSlots(List<IBoardHost> members, double anchorX, double anchorY, int gapIndex, double gapHeight, bool commit)
        {
            double y = anchorY;
            for (int i = 0; i < members.Count; i++)
            {
                if (i == gapIndex)
                    y += gapHeight + StackGap;

                var h = members[i];
                StartAnimation(h, anchorX, y, commit);
                y += GetCollapsedHeight(h) + StackGap;
            }
        }

        private static void SnapGroupSlotsImmediate(List<IBoardHost> members, double anchorX, double anchorY, bool commit)
        {
            double y = anchorY;
            for (int i = 0; i < members.Count; i++)
            {
                var h = members[i];
                CancelAnimation(h);
                h.ApplyPositionDip(anchorX, y);
                if (commit) h.CommitPositionSilently(anchorX, y);
                y += GetCollapsedHeight(h) + StackGap;
            }
            if (commit && members.Count > 0)
                members[0].BoardViewModel.NotifyDataChanged();
        }

        private static void StartAnimation(IBoardHost host, double targetX, double targetY, bool commitOnEnd)
        {
            var cur = host.GetPositionDip();
            if (Math.Abs(cur.X - targetX) < 0.8 && Math.Abs(cur.Y - targetY) < 0.8)
            {
                CancelAnimation(host);
                host.ApplyPositionDip(targetX, targetY);
                if (commitOnEnd)
                {
                    host.CommitPositionSilently(targetX, targetY);
                    host.BoardViewModel.NotifyDataChanged();
                }
                return;
            }

            _animations[host] = new ActiveAnim
            {
                Host = host,
                StartX = cur.X,
                StartY = cur.Y,
                TargetX = targetX,
                TargetY = targetY,
                StartTicks = Stopwatch.GetTimestamp(),
                CommitOnEnd = commitOnEnd
            };

            EnsureRenderingHook();
        }

        private static void CancelAnimation(IBoardHost host)
        {
            if (_animations.Remove(host) && _animations.Count == 0)
                RemoveRenderingHook();
        }

        private static void EnsureRenderingHook()
        {
            if (_isRenderingHooked) return;
            _isRenderingHooked = true;
            CompositionTarget.Rendering += OnAnimationFrame;
        }

        private static void RemoveRenderingHook()
        {
            if (!_isRenderingHooked) return;
            _isRenderingHooked = false;
            CompositionTarget.Rendering -= OnAnimationFrame;
        }

        private static void OnAnimationFrame(object sender, EventArgs e)
        {
            if (_animations.Count == 0)
            {
                RemoveRenderingHook();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double freq = Stopwatch.Frequency;
            List<ActiveAnim> finished = null;

            foreach (var anim in _animations.Values)
            {
                double elapsedMs = (now - anim.StartTicks) * 1000.0 / freq;
                double t = DesktopChecklist.Core.Helpers.Compat.Clamp(elapsedMs / AnimationDurationMs, 0.0, 1.0);
                double inv = 1.0 - t;
                double ease = 1.0 - inv * inv * inv;

                double x = anim.StartX + (anim.TargetX - anim.StartX) * ease;
                double y = anim.StartY + (anim.TargetY - anim.StartY) * ease;
                anim.Host.ApplyPositionDip(x, y);

                if (t >= 1.0)
                {
                    finished ??= new List<ActiveAnim>();
                    finished.Add(anim);
                }
            }

            if (finished != null)
            {
                IBoardHost notifyTarget = null;
                foreach (var anim in finished)
                {
                    _animations.Remove(anim.Host);
                    if (anim.CommitOnEnd)
                    {
                        anim.Host.CommitPositionSilently(anim.TargetX, anim.TargetY);
                        notifyTarget = anim.Host;
                    }
                }
                notifyTarget?.BoardViewModel.NotifyDataChanged();
            }

            if (_animations.Count == 0)
                RemoveRenderingHook();
        }

        private static int ComputeInsertionIndex(List<IBoardHost> others, double anchorY, double dragCenterY)
        {
            double y = anchorY;
            for (int i = 0; i < others.Count; i++)
            {
                double h = GetCollapsedHeight(others[i]);
                if (dragCenterY < y + h * 0.5)
                    return i;
                y += h + StackGap;
            }
            return others.Count;
        }

        private static Point GetTargetOrCurrentPosition(IBoardHost h)
        {
            if (_animations.TryGetValue(h, out var anim))
                return new Point(anim.TargetX, anim.TargetY);
            return h.GetPositionDip();
        }

        private static double GetCollapsedHeight(IBoardHost h)
        {
            if (!h.BoardViewModel.IsExpanded && h.ActualCardHeight >= 24 && h.ActualCardHeight <= 90)
                return h.ActualCardHeight;
            return DefaultCollapsedHeight;
        }

        private static double ComputeStackHeight(List<IBoardHost> members)
        {
            if (members.Count == 0) return 0;
            double total = 0;
            for (int i = 0; i < members.Count; i++)
            {
                total += GetCollapsedHeight(members[i]);
                if (i + 1 < members.Count) total += StackGap;
            }
            return total;
        }

        private static bool IsHorizontallyAligned(double x1, double w1, double x2, double w2, double maxDeltaX, double minOverlapRatio)
        {
            if (Math.Abs(x1 - x2) <= maxDeltaX) return true;
            double overlap = Math.Min(x1 + w1, x2 + w2) - Math.Max(x1, x2);
            double minW = Math.Max(1.0, Math.Min(w1, w2));
            return (overlap / minW) >= minOverlapRatio;
        }

        private static Point ClampStackAnchor(double x, double y, double stackWidth, double stackHeight)
        {
            var wa = SystemParameters.WorkArea;
            double maxX = Math.Max(wa.Left + 4, wa.Right - stackWidth - 4);
            double maxY = Math.Max(wa.Top + 4, wa.Bottom - stackHeight - 4);
            return new Point(DesktopChecklist.Core.Helpers.Compat.Clamp(x, wa.Left + 4, maxX), DesktopChecklist.Core.Helpers.Compat.Clamp(y, wa.Top + 4, maxY));
        }
    }
}