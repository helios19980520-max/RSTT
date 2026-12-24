using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using RSTT.App.Views;
using Xunit;

namespace RSTT.Speech.Tests;

[Collection(NativeInputTestGroup.Name)]
public sealed partial class UiLayoutTests
{
    /// <summary>The room a page has in the smallest and in the normal window.</summary>
    private static readonly Size[] PageSizes = [new(796, 542), new(996, 1400)];

    private static string Root
    {
        get
        {
            var root = new DirectoryInfo(TestRepository.AppWorkerRoot);
            while (!File.Exists(Path.Combine(root.FullName, "RSTT.sln"))) root = root.Parent!;
            return root.FullName;
        }
    }

    private static readonly string[] XamlFolders = ["", "Themes", "Views"];

    [Fact]
    public Task EveryPageShowsTheViewModelWithoutBrokenBindings() => TestApplication.RunAsync(async () =>
    {
        var output = Path.Combine(Root, "artifacts/test-results/ui");
        Directory.CreateDirectory(output);
        using var problems = new BindingProblems();
        await using var session = new MainViewModelSession();
        var viewModel = session.ViewModel;
        await viewModel.InitializeAsync();
        viewModel.StartStopCommand.Execute(null);
        await MainViewModelSession.WaitUntilAsync(() => viewModel.IsListening);
        await session.HearAsync("This sentence waits to be pasted. This one is still being");
        viewModel.RunDiagnosticsCommand.Execute(null);
        await MainViewModelSession.WaitUntilAsync(() => !viewModel.IsRunningDiagnostics);

        await RenderAsync("dashboard", new DashboardView(), "Windows default: Headset", "This sentence waits to be pasted.", "This one is still being");
        await RenderAsync("models", new ModelsView(), "In use", "Use this model", "Download");
        await RenderAsync("shortcuts", new ShortcutsView(), "Paste recognized text");
        await RenderAsync("performance", new PerformanceView(), "Driver found");
        await RenderAsync("captions", new CaptionsView(), "Sentences kept", "Only show settled words");
        await RenderAsync("history", new HistoryView(), "Nothing pasted yet");
        await RenderAsync("settings", new SettingsView(), "Keep running when the window is closed");
        Assert.Empty(problems.Messages);

        async Task RenderAsync(string name, UserControl page, params string[] expected)
        {
            page.DataContext = viewModel;
            page.Background = Brushes.Black;
            foreach (var size in PageSizes)
            {
                page.Measure(size);
                page.Arrange(new Rect(size));
                await TestApplication.SettleAsync();
                page.UpdateLayout();
                foreach (var text in expected) Assert.Contains(text, VisibleText(page));
                Assert.Empty(CutOffLabels(page));
            }

            var bitmap = new RenderTargetBitmap((int)page.ActualWidth, (int)page.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(page);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(output, name + ".png"));
            encoder.Save(stream);
            Assert.True(stream.Length > 1000);
        }
    });

    [Theory]
    [InlineData(null)]
    [InlineData("LevelMeter")]
    public Task BarsFillInProportionToTheirValue(string? style) => TestApplication.RunAsync(async () =>
    {
        var bar = new ProgressBar
        {
            Maximum = 1,
            Value = 0.25,
            Style = (Style)Application.Current.FindResource(style ?? (object)typeof(ProgressBar)),
        };
        bar.Measure(new Size(200, 20));
        bar.Arrange(new Rect(0, 0, 200, 20));
        await TestApplication.SettleAsync();
        bar.UpdateLayout();
        var indicator = Descendants<Border>(bar).Single(border => border.Name == "PART_Indicator");
        Assert.Equal(50, indicator.ActualWidth, 1);
    });

    [Fact]
    public void EveryStaticResourceUsedByTheAppIsDefined()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var folder = Path.Combine(Root, "src/RSTT.App");
        var files = XamlFolders
            .SelectMany(name => Directory.GetFiles(Path.Combine(folder, name), "*.xaml"))
            .Select(file => (Name: Path.GetRelativePath(folder, file), Document: XDocument.Load(file))).ToArray();
        var shared = files.Where(file => file.Name.StartsWith("Themes", StringComparison.Ordinal))
            .SelectMany(file => Keys(file.Document)).ToArray();
        Assert.NotEmpty(shared);
        // A missing key only fails when its template is first shown, long after startup.
        var missing = files.SelectMany(file =>
        {
            var known = shared.Union(Keys(file.Document)).ToHashSet(StringComparer.Ordinal);
            return file.Document.Descendants().Attributes()
                .SelectMany(attribute => StaticResourceReference().Matches(attribute.Value))
                .Select(match => match.Groups[1].Value)
                .Where(key => !known.Contains(key))
                .Select(key => $"{file.Name}: {key}");
        }).Distinct().ToArray();
        Assert.Empty(missing);

        IEnumerable<string> Keys(XDocument document) =>
            document.Descendants().Attributes(x + "Key").Select(attribute => attribute.Value);
    }

    [GeneratedRegex(@"\{StaticResource\s+([^\s{}]+)\}")]
    private static partial Regex StaticResourceReference();

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is UIElement { Visibility: not Visibility.Visible }) continue;
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static string[] VisibleText(DependencyObject parent) =>
        Descendants<TextBlock>(parent).Where(block => block.ActualHeight > 0).Select(block => block.Text).ToArray();

    /// <summary>Texts that lose their end without showing an ellipsis.</summary>
    private static string[] CutOffLabels(DependencyObject parent) => Descendants<TextBlock>(parent)
        .Where(block => block is { ActualWidth: > 0, TextWrapping: TextWrapping.NoWrap, TextTrimming: TextTrimming.None })
        .Where(block =>
        {
            var full = new FormattedText(
                block.Text, System.Globalization.CultureInfo.InvariantCulture, block.FlowDirection,
                new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
                block.FontSize, Brushes.White, 1);
            var slot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(block);
            return full.Width > slot.Width - block.Margin.Left - block.Margin.Right + 1.5;
        })
        .Select(block => block.Text).ToArray();

    private sealed class BindingProblems : TraceListener
    {
        private readonly SourceLevels _previous;

        public BindingProblems()
        {
            PresentationTraceSources.Refresh();
            _previous = PresentationTraceSources.DataBindingSource.Switch.Level;
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            PresentationTraceSources.DataBindingSource.Listeners.Add(this);
        }

        public List<string> Messages { get; } = [];

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message) => Messages.Add(message ?? string.Empty);

        protected override void Dispose(bool disposing)
        {
            PresentationTraceSources.DataBindingSource.Listeners.Remove(this);
            PresentationTraceSources.DataBindingSource.Switch.Level = _previous;
            base.Dispose(disposing);
        }
    }
}
