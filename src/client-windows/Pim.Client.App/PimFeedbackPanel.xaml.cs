using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Pim.Client.App;

public partial class PimFeedbackPanel : UserControl
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State),
        typeof(PimFeedbackState),
        typeof(PimFeedbackPanel),
        new PropertyMetadata(PimFeedbackState.Ready, OnPresentationChanged));

    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(
        nameof(Message),
        typeof(string),
        typeof(PimFeedbackPanel),
        new PropertyMetadata(string.Empty, OnPresentationChanged));

    public static readonly DependencyProperty DetailsProperty = DependencyProperty.Register(
        nameof(Details),
        typeof(string),
        typeof(PimFeedbackPanel),
        new PropertyMetadata(string.Empty, OnPresentationChanged));

    public static readonly DependencyProperty ActionTextProperty = DependencyProperty.Register(
        nameof(ActionText),
        typeof(string),
        typeof(PimFeedbackPanel),
        new PropertyMetadata(string.Empty, OnPresentationChanged));

    public static readonly DependencyProperty IsActionEnabledProperty = DependencyProperty.Register(
        nameof(IsActionEnabled),
        typeof(bool),
        typeof(PimFeedbackPanel),
        new PropertyMetadata(true, OnPresentationChanged));

    public PimFeedbackPanel()
    {
        InitializeComponent();
        UpdatePresentation();
    }

    public event RoutedEventHandler? ActionRequested;

    public PimFeedbackState State
    {
        get => (PimFeedbackState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public string Message
    {
        get => (string)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public string Details
    {
        get => (string)GetValue(DetailsProperty);
        set => SetValue(DetailsProperty, value);
    }

    public string ActionText
    {
        get => (string)GetValue(ActionTextProperty);
        set => SetValue(ActionTextProperty, value);
    }

    public bool IsActionEnabled
    {
        get => (bool)GetValue(IsActionEnabledProperty);
        set => SetValue(IsActionEnabledProperty, value);
    }

    private static void OnPresentationChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((PimFeedbackPanel)sender).UpdatePresentation();

    private void UpdatePresentation()
    {
        if (MessageText is null)
        {
            return;
        }

        MessageText.Text = Message;
        DetailsText.Text = Details;
        AutomationProperties.SetName(this, Message);
        AutomationProperties.SetHelpText(this, Details);
        AutomationProperties.SetName(ActionButton, ActionText);
        AutomationProperties.SetHelpText(ActionButton, Details);
        DetailsText.Visibility = string.IsNullOrWhiteSpace(Details)
            ? Visibility.Collapsed
            : Visibility.Visible;
        LoadingIndicator.Visibility = State == PimFeedbackState.Loading
            ? Visibility.Visible
            : Visibility.Collapsed;
        ActionButton.Content = ActionText;
        ActionButton.Visibility = State == PimFeedbackState.Error
            && !string.IsNullOrWhiteSpace(ActionText)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ActionButton.IsEnabled = IsActionEnabled;

        var isError = State == PimFeedbackState.Error;
        PanelBorder.BorderBrush = isError
            ? (System.Windows.Media.Brush)FindResource("PimDangerBrush")
            : (System.Windows.Media.Brush)FindResource("PimBorderBrush");
        MessageText.Foreground = isError
            ? (System.Windows.Media.Brush)FindResource("PimDangerBrush")
            : State == PimFeedbackState.Empty
                ? (System.Windows.Media.Brush)FindResource("PimMutedTextBrush")
                : (System.Windows.Media.Brush)FindResource("PimTextBrush");
    }

    private void OnActionClick(object sender, RoutedEventArgs e)
        => ActionRequested?.Invoke(this, e);
}
