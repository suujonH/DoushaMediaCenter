using Avalonia.Controls;
using Avalonia.Input;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>添加来源 for an item that is there already. Returns a <see cref="Result"/>, null when canceled.</summary>
internal sealed class ScrapeWindow : ChromeWindow
{
    public ScrapeWindow(LibraryService service, IReadOnlyList<string> tags)
    {
        Title = "添加来源";
        Width = 1320;
        Height = 760;
        MinWidth = 760;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var view = new ScrapeView(service, tags, "添加");
        view.Canceled += () => Close(null);
        view.Fetched += (sources, _, failures) => Close(new Result(sources, failures));
        Content = view;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
                view.Accept();
            else if (e.Key == Key.Escape && !view.Back())
                Close(null);
        };
    }

    public sealed record Result(IReadOnlyList<FetchedSource> Sources, IReadOnlyList<string> Failures);
}
