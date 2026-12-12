using System.Windows;

namespace ScreenObserver.ConfigUI.Pages;

/// <summary>例外日编辑（日期 + 备注）。</summary>
public partial class ExceptionDayDialog : Window
{
    public ExceptionDayDialog(string dates, string note)
    {
        InitializeComponent();
        DatesBox.Text = dates;
        NoteBox.Text = note;
        Loaded += (_, _) => DatesBox.Focus();
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
