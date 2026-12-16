namespace Monitor.App.Ui;

[Flags]
internal enum MiniOverlayHold { None = 0, Menu = 1, Details = 2, Drag = 4 }

[Flags]
internal enum MiniOverlayAlert { None = 0, Conflict = 1, Remote = 2, Compute = 4 }

internal enum MiniOverlayMode
{
    Dot,
    Notice,
    Summary,
    Details
}

internal sealed class MiniOverlayState(bool pinned)
{
    private const string PendingIdentity = "正在识别中";
    private const int IdentityWaitMs = 15000;
    private const int NoticeReadMs = 4000;
    private const int HoverLeaveGraceMs = 420;
    private bool _hover;
    private bool _stayCollapsedUntilLeave;
    private MiniOverlayHold _holds;
    private MiniOverlayAlert? _lastAlerts;
    private long? _reminderEnd;
    private long? _collapseAt;
    private int? _sessionId;
    private int? _latestSessionId;
    private string? _identity;
    private bool _backendIdentityPending;
    private long _identityDeadline;
    private long? _identityWaitUntil;
    private long? _noticeUntil;

    public string? Notice { get; private set; }
    public bool IsIdentityPending => _identityWaitUntil != null;
    public bool DisconnectNotice => Notice != null && _sessionId == null;
    public bool HoldsSummary => _holds != MiniOverlayHold.None || _reminderEnd != null || HoverKeepsOpen;
    public bool ShowSummary => Expanded && (Notice == null || HoldsSummary);
    public bool Expanded { get; private set; } = pinned;
    public bool Pinned { get; private set; } = pinned;
    public bool Details => (_holds & MiniOverlayHold.Details) != 0;

    public MiniOverlayMode Mode =>
        Details ? MiniOverlayMode.Details
        : Expanded ? MiniOverlayMode.Summary
        : Notice != null ? MiniOverlayMode.Notice
        : MiniOverlayMode.Dot;

    public void SetHover(bool inside, long now)
    {
        if (_hover == inside) return;
        _hover = inside;
        if (!inside) _stayCollapsedUntilLeave = false;
        Reconcile(now);
    }

    public void SetPinned(bool value, long now)
    {
        if (Pinned == value) return;
        Pinned = value;
        if (value) _stayCollapsedUntilLeave = false;
        Reconcile(now);
    }

    public void Hold(MiniOverlayHold reason, bool value, long now)
    {
        var next = value ? _holds | reason : _holds & ~reason;
        if (next == _holds) return;
        _holds = next;
        Reconcile(now);
    }

    public void ToggleDetails(long now)
    {
        if (Details) CloseDetails(now);
        else Hold(MiniOverlayHold.Details, true, now);
    }

    /// <summary>
    /// 关闭固定详情，回到与当前悬停/常亮对应的摘要或红点状态。
    /// 若在详情展开期间已展示非待确认的瞬时通知，外部关闭时一并收起，避免残留。
    /// </summary>
    public void CloseDetails(long now)
    {
        if (!Details) return;
        _holds &= ~MiniOverlayHold.Details;
        if (InteractionKeepsOpen)
        {
            Expanded = true;
            _collapseAt = null;
            return;
        }
        _collapseAt = null;
        _reminderEnd = null;
        Expanded = false;
        if (!IsIdentityPending)
        {
            Notice = null;
            _noticeUntil = null;
        }
    }

    public void CollapseNow()
    {
        // 手动收起仅关闭当前可见提示，不提前抹掉仍在进行的 15 秒身份等待状态。
        Notice = null;
        _noticeUntil = null;
        Pinned = false;
        _holds &= ~MiniOverlayHold.Details;
        _stayCollapsedUntilLeave = _hover;
        _collapseAt = null;
        _reminderEnd = null;
        Expanded = false;
    }

    public void ResetInteraction()
    {
        _hover = false;
        _holds = MiniOverlayHold.None;
        _stayCollapsedUntilLeave = false;
        _collapseAt = null;
        _reminderEnd = null;
        Expanded = Pinned;
    }

    public void ResetRemote()
    {
        _sessionId = _latestSessionId = null;
        _identity = Notice = null;
        _backendIdentityPending = false;
        _identityWaitUntil = _noticeUntil = null;
    }

    public void ObserveAlerts(MiniOverlayAlert alerts, long now)
    {
        if (_lastAlerts is { } previous && (alerts & ~previous) != MiniOverlayAlert.None)
        {
            _reminderEnd = now + 5000;
            _collapseAt = null;
            Expanded = true;
        }
        _lastAlerts = alerts;
    }

    public void Tick(long now)
    {
        if (_noticeUntil is { } noticeUntil && now >= noticeUntil)
        {
            Notice = null;
            _noticeUntil = null;
        }
        if (_identityWaitUntil is { } waitUntil && now >= waitUntil)
        {
            _identityWaitUntil = null;
            if (Notice != null) SetNotice("使用人未识别", now);
        }
        if (_reminderEnd is { } reminderEnd && now >= reminderEnd)
        {
            _reminderEnd = null;
            if (!InteractionKeepsOpen) Expanded = false;
        }
        if (_collapseAt is { } collapseAt && now >= collapseAt)
        {
            _collapseAt = null;
            if (!InteractionKeepsOpen && _reminderEnd == null) Expanded = false;
        }
    }

    public bool ObserveRemote(string? status, int? sessionId, string? identity, long now) =>
        ObserveRemote(status, sessionId, identity, identity != null, now);

    public bool ObserveRemote(string? status, int? sessionId, string? identity, bool hasDisplayIdentity, long now,
        bool backendIdentityPending = false)
    {
        if (status == "occupied" && sessionId is int id)
        {
            // 会话行号递增，已结束或已切换的会话不能重新接管界面。
            if (id < _latestSessionId || (id == _latestSessionId && _sessionId == null)) return false;
            if (id != _sessionId)
            {
                var title = _sessionId.HasValue ? "新设备已连接" : "远控已连接";
                _sessionId = _latestSessionId = id;
                _identity = identity;
                _identityDeadline = now + IdentityWaitMs;
                SetNotice(title + " · " + (identity ?? PendingIdentity), now, pending: !hasDisplayIdentity);
            }
            else if (hasDisplayIdentity && identity != _identity)
            {
                _identity = identity;
                SetNotice(identity!, now);
            }
            else if (!hasDisplayIdentity)
            {
                if (_backendIdentityPending && !backendIdentityPending)
                {
                    _identityWaitUntil = null;
                    if (Notice != null) SetNotice("使用人未识别", now);
                }
                else if (identity != _identity && (IsIdentityPending || (backendIdentityPending && now < _identityDeadline)))
                {
                    Notice = identity ?? PendingIdentity;
                    _noticeUntil = null;
                    _identityWaitUntil = _identityDeadline;
                }
                else if (_identity != null && identity == null)
                {
                    SetNotice("使用人未识别", now);
                }
                _identity = identity;
            }
            _backendIdentityPending = backendIdentityPending;
        }
        else if (status == "idle" && _sessionId.HasValue)
        {
            _sessionId = null;
            _identity = null;
            _backendIdentityPending = false;
            SetNotice("远控已断开", now);
        }
        else if (status is not ("occupied" or "idle"))
        {
            // 远控采样异常/过期/关闭时清除旧连接与待确认提示，避免掩盖当前异常状态。
            if (!DisconnectNotice)
            {
                Notice = null;
                _noticeUntil = null;
            }
        }
        return true;
    }

    private void SetNotice(string text, long now, bool pending = false)
    {
        Notice = text;
        _identityWaitUntil = pending ? now + IdentityWaitMs : null;
        _noticeUntil = pending ? null : now + NoticeReadMs;
    }

    private bool HoverKeepsOpen => _hover && !_stayCollapsedUntilLeave;
    private bool InteractionKeepsOpen => Pinned || HoverKeepsOpen || _holds != MiniOverlayHold.None;

    private void Reconcile(long now)
    {
        if (InteractionKeepsOpen || _reminderEnd != null)
        {
            Expanded = true;
            _collapseAt = null;
        }
        else if (Expanded)
            _collapseAt ??= now + HoverLeaveGraceMs;
    }
}
