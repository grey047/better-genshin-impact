using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace BetterGenshinImpact.Helpers;

/// <summary>
/// 合并悬浮日志文档维护，批量保留最新内容，不在TextChanged调用栈内逐条裁剪。
/// 日志框自己画不出来时（例如程序开着期间字体文件被更新换掉）停用它：WPF 会不停重试，
/// 每次失败都漏内存，拖住整个程序；日志框只是附带显示，文件日志不受影响。
/// </summary>
public sealed class OverlayLogDocument : IDisposable
{
    /// <summary>沿用既有显示上限；只限制UI，不裁剪文件日志。</summary>
    public const int MaximumInlines = 200, MaximumTextCharacters = 10000;
    /// <summary>接连出现这么多次界面异常，就检查是不是日志框画不出来。</summary>
    public const int FailureLimit = 5;
    /// <summary>两次异常隔得比这久就不算接连，重新数。</summary>
    private static readonly TimeSpan FailureGap = TimeSpan.FromSeconds(2);
    /// <summary>由当前窗口拥有的实际WPF控件。</summary>
    private readonly RichTextBox _box;
    /// <summary>至多一个待执行的维护回调。</summary>
    private DispatcherOperation? _pending;
    /// <summary>维护期间抑制自身文本事件，关闭后拒绝新任务。</summary>
    private bool _maintaining, _disposed;
    /// <summary>日志框停用时通知窗口断开日志来源，最多调用一次。</summary>
    private readonly Action? _onStopped;
    /// <summary>接连出现的界面异常次数。</summary>
    private int _failures;
    /// <summary>上一次界面异常的时间。</summary>
    private DateTime _lastFailureAt;

    /// <summary>必须在控件所属UI线程创建并拥有订阅。</summary>
    public OverlayLogDocument(RichTextBox box, Action? onStopped = null)
    {
        box.Dispatcher.VerifyAccess();
        _box = box;
        _onStopped = onStopped;
        _box.TextChanged += OnTextChanged;
        _box.Dispatcher.UnhandledException += OnUnhandledException;
    }

    /// <summary>只数次数，不改变异常本身的处理；够次数了另外排队检查，不在异常处理里动控件。</summary>
    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        if (_disposed) return;
        var now = DateTime.UtcNow;
        _failures = now - _lastFailureAt > FailureGap ? 1 : _failures + 1;
        _lastFailureAt = now;
        if (_failures == FailureLimit) _box.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(StopIfBroken));
    }

    /// <summary>确认是日志框画不出来才停用：现在画不出来，换成空白就能画。</summary>
    private void StopIfBroken()
    {
        _failures = 0;
        // 能画出来：异常来自别处，不是排版问题
        if (_disposed || CanLayout()) return;

        // 空白内容用系统字体，不受日志框自己的字体影响
        var document = _box.Document;
        _box.Document = new FlowDocument { FontFamily = SystemFonts.MessageFontFamily };
        if (!CanLayout())
        {
            // 空着也画不出来：毛病在别的控件，日志接着显示
            _box.Document = document;
            return;
        }

        Dispose();
        _onStopped?.Invoke();
    }

    /// <summary>立即排一次版，看会不会出错。</summary>
    private bool CanLayout()
    {
        try
        {
            _box.UpdateLayout();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>只投递一次后台优先级维护；不在插入事件内同步修改文档。</summary>
    private void OnTextChanged(object sender, TextChangedEventArgs args)
    {
        if (_disposed || _maintaining || _pending is not null || _box.Dispatcher.HasShutdownStarted) return;
        _pending = _box.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Maintain));
    }

    /// <summary>在一个Change块内批量保留尾部内容，最后统一滚动，避免递归和重复布局。</summary>
    private void Maintain()
    {
        _pending = null;
        if (_disposed) return;
        _maintaining = true;
        try
        {
            _box.BeginChange();
            try
            {
                var document = _box.Document;
                if (document.Blocks.LastBlock is Paragraph last
                    && (document.Blocks.Count > 1 || last.Inlines.Count > MaximumInlines))
                {
                    // 从尾部最多取200项，不逐项扫描/删除整个历史文档。
                    var retained = new List<Inline>(MaximumInlines);
                    for (var item = last.Inlines.LastInline; item is not null && retained.Count < MaximumInlines; item = item.PreviousInline)
                        retained.Add(item);
                    retained.Reverse();
                    document.Blocks.Clear();
                    var paragraph = new Paragraph { Margin = last.Margin };
                    paragraph.Inlines.AddRange(retained);
                    document.Blocks.Add(paragraph);
                }

                var text = new TextRange(document.ContentStart, document.ContentEnd).Text;
                if (text.Length > MaximumTextCharacters)
                {
                    // 给段落结束符留空间；只在超限时退为纯文本，保留最新文字及完整Unicode字符。
                    var start = text.Length - (MaximumTextCharacters - 2);
                    if (char.IsLowSurrogate(text[start]) && start > 0 && char.IsHighSurrogate(text[start - 1])) start++;
                    document.Blocks.Clear();
                    document.Blocks.Add(new Paragraph(new Run(text[start..])));
                }
            }
            finally { _box.EndChange(); }
            _box.ScrollToEnd();
        }
        finally { _maintaining = false; }
    }

    /// <summary>窗口关闭时退订并撤销唯一待办，迟到回调也会检查已释放状态。</summary>
    public void Dispose()
    {
        _box.Dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _box.TextChanged -= OnTextChanged;
        _box.Dispatcher.UnhandledException -= OnUnhandledException;
        _pending?.Abort();
        _pending = null;
    }
}
