using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace WinRedisClient.App.Views;

/// <summary>Highlight the matched text on realized rows only, including recycled containers.</summary>
public sealed class KeyNameText : TextBlock
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(KeyNameText), new PropertyMetadata("", OnChanged));
    public static readonly DependencyProperty QueryProperty = DependencyProperty.Register(
        nameof(Query), typeof(string), typeof(KeyNameText), new PropertyMetadata("", OnChanged));

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Query { get => (string)GetValue(QueryProperty); set => SetValue(QueryProperty, value); }

    private static void OnChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var block = (KeyNameText)sender;
        var name = block.Label ?? string.Empty;
        var query = block.Query?.Trim();
        var index = string.IsNullOrEmpty(query) ? -1 : name.IndexOf(query, StringComparison.Ordinal);
        if (index < 0)
        {
            block.Inlines.Clear();
            block.Text = name;
            return;
        }
        block.Inlines.Clear();
        block.Inlines.Add(new Run(name[..index]));
        var match = new Run(name.Substring(index, query!.Length)) { FontWeight = FontWeights.Bold };
        match.SetResourceReference(BackgroundProperty, "WarningLightBrush");
        match.SetResourceReference(ForegroundProperty, "WarningBrush");
        block.Inlines.Add(match);
        block.Inlines.Add(new Run(name[(index + query.Length)..]));
    }
}
