namespace TsubasaSharp.Client.Core;

public enum ShellPage
{
    Dashboard = 0,
    Nodes = 1,
    Connections = 2,
    Logs = 3,
    Settings = 4,
}

public sealed class ShellNavigationModel
{
    private readonly object _gate = new();
    private ShellPage _currentPage = ShellPage.Dashboard;

    public ShellPage CurrentPage
    {
        get
        {
            lock (_gate)
            {
                return _currentPage;
            }
        }
    }

    public bool Navigate(ShellPage page)
    {
        if (!Enum.IsDefined(page))
        {
            throw new ArgumentOutOfRangeException(nameof(page), page, "Unknown shell page.");
        }

        lock (_gate)
        {
            if (_currentPage == page)
            {
                return false;
            }

            _currentPage = page;
            return true;
        }
    }
}
