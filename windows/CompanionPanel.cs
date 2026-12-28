using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

internal sealed class CompanionPanel : Window
{
    readonly Companion companion;
    readonly ListBox sections = new ListBox { FontSize = 15, BorderThickness = new Thickness(0), Padding = new Thickness(5) };
    readonly TextBlock heading = new TextBlock { FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly CheckBox permission = new CheckBox { Content = "Разрешить эту возможность", Margin = new Thickness(0,12,0,10) };
    readonly CheckBox discover = new CheckBox { Content = "Искать пары и среди недобавленных программ (имена процессов)", Margin = new Thickness(0,0,0,10) };
    readonly CheckBox pause = new CheckBox { Content = "Пауза локальных команд и правил", Margin = new Thickness(0,0,0,16) };
    readonly TextBox content = Box(), input = Box(), result = Box();
    readonly Button send = new Button { Content = "Выполнить", Padding = new Thickness(14,7,14,7), IsDefault = true, Margin = new Thickness(8,0,0,0) };
    static TextBox Box() => new TextBox { TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(9), BorderThickness = new Thickness(1), BorderBrush = Brushes.LightGray, IsReadOnly = true, Background = Brushes.White };
    Companion.Feature Feature => sections.SelectedIndex >= 0 && sections.SelectedIndex < companion.Features.Count ? companion.Features[sections.SelectedIndex] : null;
    int Extra => sections.SelectedIndex - companion.Features.Count;
    public CompanionPanel(Companion owner)
    {
        companion = owner; Title = "Cat Cursor · Локальный помощник"; Width = 860; Height = 620; MinWidth = 680; MinHeight = 480;
        Background = new SolidColorBrush(Color.FromRgb(251,248,240)); FontSize = 14; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        input.ToolTip = "Введите команду по примеру выше. Результат появится в поле над строкой ввода.";
        var root = new DockPanel { Margin = new Thickness(18) }; Content = root;
        DockPanel.SetDock(pause,Dock.Top); root.Children.Add(pause);
        sections.Width = 245; sections.Margin = new Thickness(0,0,18,0); root.Children.Add(sections);
        foreach (var f in companion.Features) sections.Items.Add(f.Title);
        foreach (string label in new[]{"Уведомления", "Журнал действий", "Исключения наблюдения"}) sections.Items.Add(label);
        sections.ItemContainerStyle = new System.Windows.Style(typeof(ListBoxItem)) { Setters = { new Setter(PaddingProperty,new Thickness(8,10,8,10)) } };
        var right = new DockPanel(); root.Children.Add(right);
        DockPanel.SetDock(heading,Dock.Top); right.Children.Add(heading);
        DockPanel.SetDock(permission,Dock.Top); right.Children.Add(permission);
        DockPanel.SetDock(discover,Dock.Top); right.Children.Add(discover);
        discover.Click += (s,e) => Change("discover",discover.IsChecked == true);
        var row = new DockPanel { Margin = new Thickness(0,10,0,0) }; DockPanel.SetDock(row,Dock.Bottom); right.Children.Add(row);
        DockPanel.SetDock(send,Dock.Right); row.Children.Add(send); input.IsReadOnly = false; input.MaxHeight = 80; row.Children.Add(input);
        result.Height = 125; result.Margin = new Thickness(0,10,0,0); DockPanel.SetDock(result,Dock.Bottom); right.Children.Add(result);
        right.Children.Add(content);
        pause.Click += (s,e) => Change("pause",pause.IsChecked == true);
        permission.Click += (s,e) => Change(Feature.Id,permission.IsChecked == true);
        sections.SelectionChanged += (s,e) => Refresh(true);
        send.Click += (s,e) => Execute();
        companion.Changed += Update; Closed += (s,e) => companion.Changed -= Update;
        sections.SelectedIndex = 0;
    }
    void Change(string id,bool on)
    {
        try { companion.Set(id,on); }
        catch (Exception ex) { MessageBox.Show(this,ex.Message,Title); Update(); }
    }
    void Update() => Refresh(false);
    void Refresh(bool selecting)
    {
        var f = Feature;
        pause.IsChecked = companion.Paused; permission.IsChecked = f != null && companion.Enabled(f.Id);
        discover.IsChecked = companion.Enabled("discover");
        discover.Visibility = f?.Id == "apps" ? Visibility.Visible : Visibility.Collapsed;
        discover.IsEnabled = permission.IsChecked == true;
        permission.Visibility = f == null ? Visibility.Collapsed : Visibility.Visible;
        input.Visibility = result.Visibility = f == null ? Visibility.Collapsed : Visibility.Visible;
        send.Visibility = f != null || Extra == 2 ? Visibility.Visible : Visibility.Collapsed;
        input.IsEnabled = send.IsEnabled = Extra == 2 || (permission.IsChecked == true && !companion.Paused);
        if (selecting) { input.Clear(); result.Clear(); }
        if (sections.SelectedItem == null) return;
        heading.Text = sections.SelectedItem.ToString();
        content.IsReadOnly = Extra != 2; content.AcceptsReturn = Extra == 2;
        send.Content = Extra == 2 ? "Сохранить" : "Выполнить";
        try {
            if (f != null) content.Text = f.Help + "\n\nКоманды можно вводить здесь или в чате питомца.";
            else if (Extra == 0) content.Text = companion.Inbox.Length == 0 ? "Здесь появятся сообщения за текущий сеанс." : companion.Inbox;
            else if (Extra == 1) content.Text = companion.Journal;
            else if (selecting) {
                heading.Text = "Исключения: одно имя процесса на строку, без .exe";
                content.Text = File.Exists(companion.Exclusions) ? File.ReadAllText(companion.Exclusions) : "";
            }
        } catch (IOException) { content.Text = "Ошибка чтения данных."; }
        catch (UnauthorizedAccessException) { content.Text = "Нет доступа к данным."; }
    }
    void Execute()
    {
        if (Feature != null) { result.Text = companion.Handle(input.Text,Feature.Id) ?? "Введи команду."; return; }
        if (Extra != 2) return;
        try {
            var names = content.Text.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries).Select(x=>x.Trim()).Where(x=>x.Length>0).ToArray();
            if (names.Any(n=>n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || n.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Нужны имена процессов без пути и .exe");
            Directory.CreateDirectory(Path.GetDirectoryName(companion.Exclusions));
            string temp = companion.Exclusions + ".new";
            File.WriteAllLines(temp,names);
            if (File.Exists(companion.Exclusions)) File.Replace(temp,companion.Exclusions,null);
            else File.Move(temp,companion.Exclusions);
            MessageBox.Show(this,"Сохранено. При наличии исключений снимки экрана отключены. Прежние записи сохраняются.",Title);
        } catch (Exception ex) { MessageBox.Show(this,ex.Message,Title); }
    }
}
