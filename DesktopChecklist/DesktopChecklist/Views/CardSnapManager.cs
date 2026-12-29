using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopChecklist.Core.Helpers;

namespace DesktopChecklist.Views
{
    public static class CardSnapManager
    {
        private const double StackGap = 4.0;
        private const double DefaultCollapsedHeight = 43.0;
        private const double ExpandedHeaderAndChrome = 57.0;
        private const double SnapAttachX = 56.0;
        private const double SnapAttachY = 34.0;
        private const double DetachX = 68.0;
        private const double DetachY = 50.0;
        private const double MinSyncedWidth = 150.0;
        private const double MaxSyncedWidth = 280.0;
        private const double SnappedMaxBodyCap = 340.0;
        private const double SnappedReadableBudgetFloor = 165.0;
        private const double StandaloneMaxBodyCap = 420.0;
        private const double AnimationDurationMs = 210.0;

        private sealed class ActiveAnim
        {
            public IBoardHost Host;
            public double StartX, StartY;
            public double TargetX, TargetY;
            public long StartTicks;
            public bool CommitOnEnd;
        }

        private sealed class ActiveSizeAnim
        {
            public IBoardHost Host;
            public double StartW, TargetW;
            public double StartBodyH, TargetBodyH;
            public double TargetTotalH;
            public bool IsExpanding;
            public long StartTicks;
        }

        private static readonly List<IBoardHost> _hosts = new();
        private static readonly Dictionary<IBoardHost, ActiveAnim> _animations = new();
        private static readonly Dictionary<IBoardHost, ActiveSizeAnim> _sizeAnimations = new();
        private static readonly HashSet<IBoardHost> _autoCollapsingHosts = new();
        private static readonly Dictionary<string, double> _groupAnchorX = new();
        private static readonly Dictionary<string, double> _savedPreExpandAnchorY = new();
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
            CancelAllAnimations(host);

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

        public static double GetMaxBodyHeightBudget(IBoardHost host)
        {
            if (host == null)
                return Math.Min(StandaloneMaxBodyCap, Math.Max(220.0, SystemParameters.WorkArea.Height * 0.50));

            string gid = host.BoardViewModel?.SnapGroupId;
            if (string.IsNullOrEmpty(gid))
                return Math.Min(StandaloneMaxBodyCap, Math.Max(220.0, SystemParameters.WorkArea.Height * 0.50));

            var members = GetGroupMembers(gid);
            if (members.Count < 2)
                return Math.Min(StandaloneMaxBodyCap, Math.Max(220.0, SystemParameters.WorkArea.Height * 0.50));

            return ComputeSnappedBodyBudget(host, members);
        }

        private static double ComputeSnappedBodyBudget(IBoardHost expandedHost, List<IBoardHost> members)
        {
            double workHeight = Math.Max(320.0, SystemParameters.WorkArea.Height - 20.0);
            double siblingsHeight = 0.0;
            int siblingCount = 0;

            for (int i = 0; i < members.Count; i++)
            {
                var m = members[i];
                if (ReferenceEquals(m, expandedHost)) continue;
                siblingsHeight += GetCollapsedHeight(m);
                siblingCount++;
            }

            if (siblingCount > 0)
                siblingsHeight += siblingCount * StackGap;

            double availableBody = workHeight - siblingsHeight - ExpandedHeaderAndChrome;
            double cap = Math.Min(SnappedMaxBodyCap, Math.Max(SnappedReadableBudgetFloor, availableBody));
            return Math.Floor(cap);
        }

        public static void OnCardExpandChanged(IBoardHost host, bool isExpanding)
        {
            if (host == null || !host.IsHostReady) return;
            if (_autoCollapsingHosts.Contains(host)) return;

            CancelSizeAnimation(host);
            long nowTicks = Stopwatch.GetTimestamp();

            string gid = host.BoardViewModel.SnapGroupId;
            var members = !string.IsNullOrEmpty(gid) ? GetGroupMembers(gid) : null;

            if (members != null && members.Count >= 2)
            {
                double syncedW = SyncGroupWidths(members);
                double anchorX = ResolveGroupAnchorX(gid, members);

                var otherExpanded = members
                    .Where(m => !ReferenceEquals(m, host) && m.BoardViewModel.IsExpanded)
                    .ToList();

                if (isExpanding)
                {
                    if (otherExpanded.Count == 0 && !_savedPreExpandAnchorY.ContainsKey(gid))
                    {
                        _savedPreExpandAnchorY[gid] = GetTargetOrCurrentPosition(members[0]).Y;
                    }

                    // Single-Expanded Accordion: smoothly collapse any sibling open card in lockstep
                    foreach (var other in otherExpanded)
                    {
                        CancelSizeAnimation(other);
                        _autoCollapsingHosts.Add(other);
                        try
                        {
                            other.BoardViewModel.IsExpanded = false;
                        }
                        finally
                        {
                            _autoCollapsingHosts.Remove(other);
                        }

                        other.PrepareExpandAnimation(
                            isExpanding: false,
                            targetCollapsedWidth: syncedW,
                            maxBodyHeightBudget: SnappedMaxBodyCap,
                            out double oStartW,
                            out double oTargetW,
                            out double oStartBodyH,
                            out double oTargetBodyH,
                            out double oTargetTotalH);

                        _sizeAnimations[other] = new ActiveSizeAnim
                        {
                            Host = other,
                            StartW = oStartW,
                            TargetW = oTargetW,
                            StartBodyH = oStartBodyH,
                            TargetBodyH = oTargetBodyH,
                            TargetTotalH = oTargetTotalH,
                            IsExpanding = false,
                            StartTicks = nowTicks
                        };
                    }
                }

                double budget = isExpanding ? ComputeSnappedBodyBudget(host, members) : SnappedMaxBodyCap;

                host.PrepareExpandAnimation(
                    isExpanding,
                    syncedW,
                    budget,
                    out double startW,
                    out double targetW,
                    out double startBodyH,
                    out double targetBodyH,
                    out double targetTotalH);

                _sizeAnimations[host] = new ActiveSizeAnim
                {
                    Host = host,
                    StartW = startW,
                    TargetW = targetW,
                    StartBodyH = startBodyH,
                    TargetBodyH = targetBodyH,
                    TargetTotalH = targetTotalH,
                    IsExpanding = isExpanding,
                    StartTicks = nowTicks
                };

                double desiredAnchorY = _savedPreExpandAnchorY.TryGetValue(gid, out double savedY)
                    ? savedY
                    : GetTargetOrCurrentPosition(members[0]).Y;

                if (!isExpanding && otherExpanded.Count == 0)
                {
                    _savedPreExpandAnchorY.Remove(gid);
                }

                double totalH = ComputeStackHeight(members);
                var clamped = ClampStackAnchor(anchorX, desiredAnchorY, syncedW, totalH);
                _groupAnchorX[gid] = clamped.X;

                AnimateGroupSlots(members, clamped.X, clamped.Y, syncedW, gapIndex: -1, gapHeight: 0, commit: true, syncTicks: nowTicks);
                EnsureRenderingHook();
            }
            else
            {
                double standaloneBudget = Math.Min(StandaloneMaxBodyCap, Math.Max(220.0, SystemParameters.WorkArea.Height * 0.50));
                host.PrepareExpandAnimation(
                    isExpanding,
                    double.NaN,
                    standaloneBudget,
                    out double startW,
                    out double targetW,
                    out double startBodyH,
                    out double targetBodyH,
                    out double targetTotalH);

                _sizeAnimations[host] = new ActiveSizeAnim
                {
                    Host = host,
                    StartW = startW,
                    TargetW = targetW,
                    StartBodyH = startBodyH,
                    TargetBodyH = targetBodyH,
                    TargetTotalH = targetTotalH,
                    IsExpanding = isExpanding,
                    StartTicks = nowTicks
                };

                if (isExpanding)
                {
                    var cur = GetTargetOrCurrentPosition(host);
                    var wa = SystemParameters.WorkArea;
                    double targetX = Compat.Clamp(cur.X, wa.Left + 4, Math.Max(wa.Left + 4, wa.Right - targetW - 6));
                    double targetY = Compat.Clamp(cur.Y, wa.Top + 4, Math.Max(wa.Top + 4, wa.Bottom - targetTotalH - 6));
                    if (Math.Abs(targetX - cur.X) >= 0.8 || Math.Abs(targetY - cur.Y) >= 0.8)
                        StartAnimation(host, targetX, targetY, commitOnEnd: true, syncTicks: nowTicks);
                }

                EnsureRenderingHook();
            }
        }

        public static void OnCardContentResized(IBoardHost host, bool animate)
        {
            if (host == null || !host.IsHostReady) return;
            string gid = host.BoardViewModel.SnapGroupId;
            if (string.IsNullOrEmpty(gid)) return;

            var members = GetGroupMembers(gid);
            if (members.Count < 2) return;

            double syncedW = SyncGroupWidths(members);
            double anchorX = ResolveGroupAnchorX(gid, members);
            double anchorY = _savedPreExpandAnchorY.TryGetValue(gid, out double savedY)
                ? savedY
                : GetTargetOrCurrentPosition(members[0]).Y;
            double totalH = ComputeStackHeight(members);
            var clamped = ClampStackAnchor(anchorX, anchorY, syncedW, totalH);
            _groupAnchorX[gid] = clamped.X;

            if (animate)
                AnimateGroupSlots(members, clamped.X, clamped.Y, syncedW, gapIndex: -1, gapHeight: 0, commit: true);
            else
                SnapGroupSlotsImmediate(members, clamped.X, clamped.Y, syncedW, commit: false);
        }

        public static void OnCardCollapsed(IBoardHost host)
        {
            OnCardExpandChanged(host, isExpanding: false);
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
            CancelPositionAnimation(dragged);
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
                _savedPreExpandAnchorY.Remove(gid);
                var members = GetGroupMembers(gid);
                if (members.Count >= 2)
                {
                    var anchorPos = members[0].GetPositionDip();
                    _previewGroupId = gid;
                    _previewAnchorX = ResolveGroupAnchorX(gid, members);
                    _previewAnchorY = anchorPos.Y;
                    _previewIndex = Math.Max(0, members.IndexOf(dragged));
                }
                else
                {
                    dragged.BoardViewModel.SnapGroupId = string.Empty;
                    dragged.BoardViewModel.SnapOrder = 0;
                    SetCardSyncedWidth(dragged, double.NaN);
                    _groupAnchorX.Remove(gid);
                }
            }
        }

        public static void OnDragMove(IBoardHost dragged)
        {
            if (!ReferenceEquals(_draggedHost, dragged) || dragged.BoardViewModel.IsExpanded) return;

            long now = Compat.TickCount64;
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
                    double syncedW = GetGroupCollapsedWidth(others);
                    double totalHeight = ComputeStackHeight(others) + dh + StackGap;

                    bool nearX = IsHorizontallyAligned(dragPos.X, dw, _previewAnchorX, syncedW, DetachX, 0.35);
                    bool nearY = dragPos.Y >= (_previewAnchorY - dh - DetachY) &&
                                 dragPos.Y <= (_previewAnchorY + totalHeight + DetachY);

                    if (nearX && nearY)
                    {
                        int newIdx = ComputeInsertionIndex(others, _previewAnchorY, dragCenterY);
                        if (newIdx != _previewIndex)
                        {
                            _previewIndex = newIdx;
                            AnimateGroupSlots(others, _previewAnchorX, _previewAnchorY, syncedW, gapIndex: newIdx, gapHeight: dh, commit: false);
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

                double gx = ResolveGroupAnchorX(gid, members);
                double gy = GetTargetOrCurrentPosition(members[0]).Y;
                double gw = GetGroupCollapsedWidth(members);
                double gh = ComputeStackHeight(members);

                bool nearX = IsHorizontallyAligned(dragPos.X, dw, gx, gw, SnapAttachX, 0.45);
                bool nearY = dragPos.Y >= (gy - dh - SnapAttachY) &&
                             dragPos.Y <= (gy + gh + SnapAttachY);

                if (nearX && nearY)
                {
                    double dist = Math.Abs(dragPos.X - gx) +
                                  Math.Abs(dragCenterY - (gy + gh * 0.5)) * 0.25;
                    if (dist < bestGroupDist)
                    {
                        bestGroupDist = dist;
                        bestGroup = gid;
                        bestGroupX = gx;
                        bestGroupY = gy;
                        bestGroupIdx = ComputeInsertionIndex(members, gy, dragCenterY);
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
                double syncedW = GetGroupCollapsedWidth(members);
                AnimateGroupSlots(members, _previewAnchorX, _previewAnchorY, syncedW, gapIndex: _previewIndex, gapHeight: dh, commit: false);
                return;
            }

            IBoardHost bestSolo = null;
            double bestSoloDist = double.MaxValue;
            int bestSoloIdx = 1;

            foreach (var solo in candidates.Where(h => !h.BoardViewModel.IsExpanded && string.IsNullOrEmpty(h.BoardViewModel.SnapGroupId)))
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
                        _savedPreExpandAnchorY.Remove(gid);
                        var others = GetGroupMembers(gid, excluded: dragged);
                        int insertIdx = Compat.Clamp(_previewIndex, 0, others.Count);

                        dragged.BoardViewModel.SnapGroupId = gid;
                        others.Insert(insertIdx, dragged);

                        for (int i = 0; i < others.Count; i++)
                            others[i].BoardViewModel.SnapOrder = i;

                        double syncedWidth = SyncGroupWidths(others);
                        var clampedAnchor = ClampStackAnchor(_previewAnchorX, _previewAnchorY, syncedWidth, ComputeStackHeight(others));
                        _groupAnchorX[gid] = clampedAnchor.X;
                        AnimateGroupSlots(others, clampedAnchor.X, clampedAnchor.Y, syncedWidth, gapIndex: -1, gapHeight: 0, commit: true);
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
                        _groupAnchorX[newGid] = clampedAnchor.X;
                        AnimateGroupSlots(pair, clampedAnchor.X, clampedAnchor.Y, syncedWidth, gapIndex: -1, gapHeight: 0, commit: true);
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
                        _groupAnchorX[newGid] = anchor.X;
                        SnapGroupSlotsImmediate(chain, anchor.X, anchor.Y, syncedW, commit: true);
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
            if (members.Count == 0)
            {
                _groupAnchorX.Remove(groupId);
                _savedPreExpandAnchorY.Remove(groupId);
                return;
            }

            if (members.Count == 1 && gapIndex < 0)
            {
                var lone = members[0];
                lone.BoardViewModel.SnapGroupId = string.Empty;
                lone.BoardViewModel.SnapOrder = 0;
                SetCardSyncedWidth(lone, double.NaN);
                _groupAnchorX.Remove(groupId);
                _savedPreExpandAnchorY.Remove(groupId);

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
            double anchorX = overrideAnchorX ?? ResolveGroupAnchorX(groupId, members);
            double anchorY = overrideAnchorY ?? GetTargetOrCurrentPosition(members[0]).Y;

            double totalH = ComputeStackHeight(members) + (gapIndex >= 0 ? gapHeight + StackGap : 0);
            var clamped = ClampStackAnchor(anchorX, anchorY, syncedW, totalH);
            _groupAnchorX[groupId] = clamped.X;

            if (animate)
                AnimateGroupSlots(members, clamped.X, clamped.Y, syncedW, gapIndex, gapHeight, commit);
            else
                SnapGroupSlotsImmediate(members, clamped.X, clamped.Y, syncedW, commit);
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

        private static double ResolveGroupAnchorX(string groupId, List<IBoardHost> members)
        {
            if (!string.IsNullOrEmpty(groupId) && _groupAnchorX.TryGetValue(groupId, out double savedX))
                return savedX;

            var collapsed = members.FirstOrDefault(m => !m.BoardViewModel.IsExpanded);
            double x = collapsed != null
                ? GetTargetOrCurrentPosition(collapsed).X
                : GetTargetOrCurrentPosition(members[0]).X;

            if (!string.IsNullOrEmpty(groupId))
                _groupAnchorX[groupId] = x;
            return x;
        }

        private static double GetGroupCollapsedWidth(List<IBoardHost> members)
        {
            foreach (var m in members)
            {
                if (!double.IsNaN(m.BoardViewModel.CollapsedSyncedWidth) && m.BoardViewModel.CollapsedSyncedWidth >= MinSyncedWidth)
                    return m.BoardViewModel.CollapsedSyncedWidth;
            }
            return SyncGroupWidths(members);
        }

        private static double SyncGroupWidths(List<IBoardHost> members)
        {
            double maxW = MinSyncedWidth;
            foreach (var h in members)
            {
                double nat = h.MeasureNaturalCollapsedWidth();
                if (nat > maxW) maxW = nat;
            }
            double targetW = Compat.Clamp(Math.Ceiling(maxW), MinSyncedWidth, MaxSyncedWidth);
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
                if (!vm.IsExpanded && !_sizeAnimations.ContainsKey(host))
                    host.RefreshSizeForSnap();
            }
        }

        private static double ComputeMemberSlotX(IBoardHost h, double anchorX, double syncedWidth)
        {
            if (!h.BoardViewModel.IsExpanded)
                return anchorX;

            double expandedW = Math.Max(h.BoardViewModel.Width, syncedWidth);
            var wa = SystemParameters.WorkArea;
            if (anchorX + expandedW > wa.Right - 6)
            {
                double rightAlignedX = anchorX + syncedWidth - expandedW;
                return Compat.Clamp(rightAlignedX, wa.Left + 4, Math.Max(wa.Left + 4, wa.Right - expandedW - 6));
            }
            return anchorX;
        }

        private static void AnimateGroupSlots(
            List<IBoardHost> members,
            double anchorX,
            double anchorY,
            double syncedWidth,
            int gapIndex,
            double gapHeight,
            bool commit,
            long? syncTicks = null)
        {
            long ticks = syncTicks ?? Stopwatch.GetTimestamp();
            double y = anchorY;
            for (int i = 0; i < members.Count; i++)
            {
                if (i == gapIndex)
                    y += gapHeight + StackGap;

                var h = members[i];
                double slotX = ComputeMemberSlotX(h, anchorX, syncedWidth);
                StartAnimation(h, slotX, y, commit, ticks);
                y += GetMemberSlotHeight(h) + StackGap;
            }
        }

        private static void SnapGroupSlotsImmediate(
            List<IBoardHost> members,
            double anchorX,
            double anchorY,
            double syncedWidth,
            bool commit)
        {
            double y = anchorY;
            for (int i = 0; i < members.Count; i++)
            {
                var h = members[i];
                CancelPositionAnimation(h);
                double slotX = ComputeMemberSlotX(h, anchorX, syncedWidth);
                h.ApplyPositionDip(slotX, y);
                if (commit) h.CommitPositionSilently(slotX, y);
                y += GetMemberSlotHeight(h) + StackGap;
            }
            if (commit && members.Count > 0)
                members[0].BoardViewModel.NotifyDataChanged();
        }

        private static void StartAnimation(IBoardHost host, double targetX, double targetY, bool commitOnEnd, long? syncTicks = null)
        {
            var cur = host.GetPositionDip();
            if (Math.Abs(cur.X - targetX) < 0.8 && Math.Abs(cur.Y - targetY) < 0.8)
            {
                CancelPositionAnimation(host);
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
                StartTicks = syncTicks ?? Stopwatch.GetTimestamp(),
                CommitOnEnd = commitOnEnd
            };

            EnsureRenderingHook();
        }

        private static void CancelPositionAnimation(IBoardHost host)
        {
            if (_animations.Remove(host) && _animations.Count == 0 && _sizeAnimations.Count == 0)
                RemoveRenderingHook();
        }

        private static void CancelSizeAnimation(IBoardHost host)
        {
            if (_sizeAnimations.Remove(host) && _animations.Count == 0 && _sizeAnimations.Count == 0)
                RemoveRenderingHook();
        }

        private static void CancelAllAnimations(IBoardHost host)
        {
            _animations.Remove(host);
            _sizeAnimations.Remove(host);
            if (_animations.Count == 0 && _sizeAnimations.Count == 0)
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
            if (_animations.Count == 0 && _sizeAnimations.Count == 0)
            {
                RemoveRenderingHook();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double freq = Stopwatch.Frequency;

            List<ActiveSizeAnim> finishedSizes = null;
            foreach (var sa in _sizeAnimations.Values)
            {
                double elapsedMs = (now - sa.StartTicks) * 1000.0 / freq;
                double t = Compat.Clamp(elapsedMs / AnimationDurationMs, 0.0, 1.0);
                double inv = 1.0 - t;
                double ease = 1.0 - inv * inv * inv;

                double w = sa.StartW + (sa.TargetW - sa.StartW) * ease;
                double bh = sa.StartBodyH + (sa.TargetBodyH - sa.StartBodyH) * ease;
                double op = sa.IsExpanding
                    ? Math.Min(1.0, ease * 1.45)
                    : Math.Max(0.0, 1.0 - ease * 1.55);

                sa.Host.ApplyExpandAnimationFrame(w, bh, op);

                if (t >= 1.0)
                {
                    finishedSizes ??= new List<ActiveSizeAnim>();
                    finishedSizes.Add(sa);
                }
            }

            if (finishedSizes != null)
            {
                foreach (var sa in finishedSizes)
                {
                    _sizeAnimations.Remove(sa.Host);
                    sa.Host.FinishExpandAnimation(sa.IsExpanding);
                }
            }

            List<ActiveAnim> finishedPos = null;
            foreach (var anim in _animations.Values)
            {
                double elapsedMs = (now - anim.StartTicks) * 1000.0 / freq;
                double t = Compat.Clamp(elapsedMs / AnimationDurationMs, 0.0, 1.0);
                double inv = 1.0 - t;
                double ease = 1.0 - inv * inv * inv;

                double x = anim.StartX + (anim.TargetX - anim.StartX) * ease;
                double y = anim.StartY + (anim.TargetY - anim.StartY) * ease;
                anim.Host.ApplyPositionDip(x, y);

                if (t >= 1.0)
                {
                    finishedPos ??= new List<ActiveAnim>();
                    finishedPos.Add(anim);
                }
            }

            if (finishedPos != null)
            {
                IBoardHost notifyTarget = null;
                foreach (var anim in finishedPos)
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

            if (_animations.Count == 0 && _sizeAnimations.Count == 0)
                RemoveRenderingHook();
        }

        private static int ComputeInsertionIndex(List<IBoardHost> others, double anchorY, double dragCenterY)
        {
            double y = anchorY;
            for (int i = 0; i < others.Count; i++)
            {
                double h = GetMemberSlotHeight(others[i]);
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
            if (!h.BoardViewModel.IsExpanded && !_sizeAnimations.ContainsKey(h) &&
                h.ActualCardHeight >= 24 && h.ActualCardHeight <= 90)
                return h.ActualCardHeight;
            return DefaultCollapsedHeight;
        }

        private static double GetMemberSlotHeight(IBoardHost h)
        {
            if (_sizeAnimations.TryGetValue(h, out var sa))
                return sa.TargetTotalH;

            if (h.BoardViewModel.IsExpanded)
                return h.GetExpectedTotalHeight();

            return GetCollapsedHeight(h);
        }

        private static double ComputeStackHeight(List<IBoardHost> members)
        {
            if (members.Count == 0) return 0;
            double total = 0;
            for (int i = 0; i < members.Count; i++)
            {
                total += GetMemberSlotHeight(members[i]);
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
            return new Point(Compat.Clamp(x, wa.Left + 4, maxX), Compat.Clamp(y, wa.Top + 4, maxY));
        }
    }
}