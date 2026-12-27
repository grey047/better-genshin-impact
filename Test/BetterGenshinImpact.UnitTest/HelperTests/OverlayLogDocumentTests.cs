using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BetterGenshinImpact.Helpers;

namespace BetterGenshinImpact.UnitTest.HelperTests;

/// <summary>日志框画不出来时要停用，别处的异常不能误停；用独立 STA 消息循环和不显示的窗口验证。</summary>
public sealed class OverlayLogDocumentTests
{
    /// <summary>字体文件在程序运行期间没了：日志框停用一次，之后不再报错。</summary>
    [Fact]
    public Task MissingFontFile_StopsLogBoxAndErrors() => RunSta(async scene =>
    {
        var font = CreateMissingFont();
        scene.Box.Document.Blocks.Add(new Paragraph(new Run("画不出来的一行") { FontFamily = font }));
        await Task.Delay(500);

        Assert.Equal(1, scene.Stopped);
        Assert.InRange(scene.Errors, OverlayLogDocument.FailureLimit, OverlayLogDocument.FailureLimit + 5);
        var errors = scene.Errors;
        await Task.Delay(500);
        Assert.Equal(errors, scene.Errors);
    });

    /// <summary>和排版无关的异常接连出现，日志框照常显示。</summary>
    [Fact]
    public Task OtherErrors_KeepLogBox() => RunSta(async scene =>
    {
        for (var i = 0; i < 20; i++)
        {
            _ = scene.Box.Dispatcher.BeginInvoke(new Action(() => throw new InvalidOperationException("和日志框无关")));
        }

        await Task.Delay(300);
        Assert.Equal(20, scene.Errors);
        Assert.Equal(0, scene.Stopped);
        Assert.Contains("原来的内容", TextOf(scene.Box));
    });

    /// <summary>旁边的控件画不出来，日志框换成空白也没用，内容要放回去。</summary>
    [Fact]
    public Task OtherControlBroken_KeepsLogBox() => RunSta(async scene =>
    {
        var font = CreateMissingFont();
        // 另一个用流文档的控件反复画不出来
        var other = new RichTextBox { Width = 200, Height = 100 };
        scene.Root.Children.Add(other);
        await Task.Delay(100);
        other.Document.Blocks.Add(new Paragraph(new Run("别的控件") { FontFamily = font }));
        await Task.Delay(500);

        Assert.True(scene.Errors > OverlayLogDocument.FailureLimit);
        Assert.Equal(0, scene.Stopped);
        Assert.Contains("原来的内容", TextOf(scene.Box));
    });

    /// <summary>测试场景：不显示的窗口里放一个日志框，并数未处理异常。</summary>
    private sealed class Scene
    {
        /// <summary>根容器。</summary>
        public Grid Root { get; } = new();
        /// <summary>日志框。</summary>
        public RichTextBox Box { get; } = new() { Width = 400, Height = 200 };
        /// <summary>未处理异常次数。</summary>
        public int Errors { get; set; }
        /// <summary>停用通知次数。</summary>
        public int Stopped { get; set; }
    }

    /// <summary>让 WPF 记住一个字体，再删掉文件，和程序开着时字体被更新换掉一样。</summary>
    private static FontFamily CreateMissingFont()
    {
        var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "consola.ttf");
        var folder = Directory.CreateTempSubdirectory("BetterGI.OverlayFont").FullName;
        var file = Path.Combine(folder, "consola.ttf");
        File.Copy(source, file);
        var font = new FontFamily(new Uri(folder.Replace('\\', '/') + "/"), "./#Consolas");
        Assert.NotEmpty(font.GetTypefaces());
        File.Delete(file);
        Directory.Delete(folder);
        return font;
    }

    /// <summary>日志框里的全部文字。</summary>
    private static string TextOf(RichTextBox box) => new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text;

    /// <summary>在独立 STA 线程搭好场景并运行，未处理异常只计数。</summary>
    private static Task RunSta(Func<Scene, Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var scene = new Scene();
            dispatcher.UnhandledException += (_, args) =>
            {
                args.Handled = true;
                scene.Errors++;
            };
            dispatcher.BeginInvoke(new Action(async () =>
            {
                using var window = new HwndSource(new HwndSourceParameters("OverlayLogDocumentTests") { Width = 640, Height = 360, WindowStyle = 0 });
                try
                {
                    scene.Box.Document = new FlowDocument(new Paragraph(new Run("原来的内容")));
                    scene.Root.Children.Add(scene.Box);
                    window.RootVisual = scene.Root;
                    using var document = new OverlayLogDocument(scene.Box, () => scene.Stopped++);
                    await Task.Delay(100);
                    await action(scene);
                    completion.SetResult();
                }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
