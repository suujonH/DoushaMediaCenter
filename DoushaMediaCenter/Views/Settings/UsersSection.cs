using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>用户 block of 外部访问: manage the backend's Jellyfin/Web users.</summary>
public sealed class UsersSection : UserControl
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#E5484D"));
    private readonly StackPanel _body = new() { Spacing = 6 };
    private IReadOnlyList<AdminUser>? _users;
    private string? _error;
    private bool _loading;

    public UsersSection()
    {
        Content = new StackPanel
        {
            Spacing = 8,
            Children = { new TextBlock { Text = "用户", FontWeight = FontWeight.SemiBold }, _body },
        };
        AttachedToVisualTree += (_, _) => _ = ReloadAsync();
        Rebuild();
    }

    private static AdminUsersClient? CreateClient()
    {
        var publish = App.Current.Pipeline.Value.Publish;
        if (publish.Mode != PublishMode.Sync || string.IsNullOrWhiteSpace(publish.Token) ||
            !Uri.TryCreate(publish.BackendUrl?.Trim(), UriKind.Absolute, out var url))
            return null;
        return new AdminUsersClient(Http, url, publish.Token);
    }

    /// <summary>Re-lists users. actionError is the failed action's message, shown under the refreshed list.</summary>
    private async Task ReloadAsync(string? actionError = null)
    {
        var client = CreateClient();
        if (client == null)
        {
            _users = null;
            _error = null;
            Rebuild();
            return;
        }
        if (_loading)
        {
            // A list is already in flight; keep the action's message visible meanwhile.
            if (actionError != null)
            {
                _error = actionError;
                Rebuild();
            }
            return;
        }
        _loading = true;
        try
        {
            _users = await client.ListAsync();
            _error = actionError;
        }
        catch (Exception e)
        {
            _users = null;
            _error = actionError ?? e.Message;
        }
        finally
        {
            _loading = false;
        }
        Rebuild();
    }

    private void Rebuild()
    {
        var users = _users;
        _body.Children.Clear();
        if (CreateClient() == null)
        {
            _body.Children.Add(new TextBlock { Text = "先创建 Worker 或设置 Backend", Opacity = 0.6 });
            return;
        }
        if (users != null)
        {
            if (users.Count == 0)
                _body.Children.Add(new TextBlock { Text = "还没有用户", Opacity = 0.6 });
            foreach (var user in users)
                _body.Children.Add(Row(user));
        }
        var add = new Button { Content = "添加", Padding = new Thickness(16, 5), HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner)
                return;
            var dialog = new UserDialog("添加用户", true);
            if (!await dialog.ShowDialog<bool>(owner))
                return;
            await RunAsync(c => c.CreateAsync(dialog.UserName, dialog.Password, dialog.IsAdmin));
        };
        _body.Children.Add(add);
        if (_error != null)
            _body.Children.Add(new TextBlock { Text = _error, Foreground = ErrorBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap });
    }

    private Control Row(AdminUser user)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new TextBlock { Text = user.Name, FontWeight = FontWeight.SemiBold });
        if (user.IsAdmin)
            title.Children.Add(new TextBlock { Text = "管理员", FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
        info.Children.Add(title);
        var last = user.LastLoginAt is { } ms
            ? "上次登录 " + DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("yyyy-MM-dd HH:mm")
            : "从未登录";
        info.Children.Add(new TextBlock { Text = last, FontSize = 12, Opacity = 0.6 });
        grid.Children.Add(info);

        var password = new Button { Content = "改密码", Padding = new Thickness(10, 3) };
        password.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner)
                return;
            var dialog = new UserDialog($"改密码 · {user.Name}", false);
            if (await dialog.ShowDialog<bool>(owner))
                await RunAsync(c => c.UpdateAsync(user.Id, password: dialog.Password ?? ""));
        };
        var toggle = new Button { Content = user.IsAdmin ? "取消管理员" : "设为管理员", Padding = new Thickness(10, 3) };
        toggle.Click += async (_, _) => await RunAsync(c => c.UpdateAsync(user.Id, isAdmin: !user.IsAdmin));
        var delete = new Button { Content = "删除", Padding = new Thickness(10, 3) };
        delete.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner)
                return;
            if (await new ConfirmDialog("删除用户", $"删除用户「{user.Name}」？", "删除").ShowDialog<bool>(owner))
                await RunAsync(c => c.DeleteAsync(user.Id));
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { password, toggle, delete } };
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);
        return grid;
    }

    private async Task RunAsync(Func<AdminUsersClient, Task> action)
    {
        var client = CreateClient();
        if (client == null)
            return;
        string? error = null;
        try
        {
            await action(client);
        }
        catch (Exception e)
        {
            error = e.Message;
        }
        await ReloadAsync(error);
    }
}

/// <summary>Name / password / admin form. Empty password on create means no password.</summary>
internal sealed class UserDialog : ChromeWindow
{
    private readonly TextBox _name = new() { PlaceholderText = "用户名" };
    private readonly TextBox _password = new() { PlaceholderText = "密码（留空为无密码）", PasswordChar = '●' };
    private readonly CheckBox _admin = new() { Content = "管理员" };

    public string UserName => _name.Text?.Trim() ?? "";

    public string? Password => string.IsNullOrEmpty(_password.Text) ? null : _password.Text;

    public bool IsAdmin => _admin.IsChecked == true;

    public UserDialog(string title, bool create)
    {
        Title = title;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var ok = new Button { Content = "确定", Padding = new Thickness(16, 5), Classes = { "accent" }, IsDefault = true, IsEnabled = !create };
        var cancel = new Button { Content = "取消", Padding = new Thickness(16, 5), IsCancel = true };
        ok.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(24, 16, 24, 20) };
        if (create)
        {
            _name.TextChanged += (_, _) => ok.IsEnabled = UserName.Length > 0;
            stack.Children.Add(_name);
        }
        else
            _password.PlaceholderText = "新密码（留空为清除密码）";
        stack.Children.Add(_password);
        if (create)
            stack.Children.Add(_admin);
        stack.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, ok },
        });
        Content = stack;
    }
}
