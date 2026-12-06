using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input;

namespace SpanCoder.Shell
{
    public class CollabSetupWindow : Window
    {
        public bool IsCancelled { get; private set; } = true;
        public string Username { get; private set; } = "";
        public int Port { get; private set; } = 5080;
        public string HostIp { get; private set; } = "127.0.0.1";
        public string AuthToken { get; private set; } = "";

        private readonly TextBlock _errorText;
        private readonly bool _isHost;
        private readonly TextBox _usernameInput;
        private readonly TextBox _connectionInput;
        private readonly TextBox _tokenInput;

        public CollabSetupWindow(bool isHost)
        {
            _isHost = isHost;
            Title = isHost ? "Host Collaboration" : "Join Collaboration";
            AutomationProperties.SetAutomationId(this, "Collab.Window");
            Width = 420;
            Height = 360;
            MinHeight = 340;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            SystemDecorations = SystemDecorations.None;
            CanResize = false;

            var mainBorder = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#1E1E1F")),
                BorderBrush = new SolidColorBrush(Color.Parse("#3C3C3C")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(20),
                ClipToBounds = true
            };

            var mainGrid = new Grid();
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Header
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star)); // Inputs
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Buttons

            // Header Layout (Title + Help + Close X)
            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

            var titleText = new TextBlock
            {
                Text = isHost ? "Host Collaboration Session" : "Join Collaboration Session",
                Foreground = Brushes.White,
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            headerGrid.Children.Add(titleText);
            Grid.SetColumn(titleText, 0);

            var helpButton = new Button
            {
                Content = "?",
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 6, 0),
                Foreground = new SolidColorBrush(Color.Parse("#9CDCFE")),
                Background = new SolidColorBrush(Color.Parse("#2D2D30")),
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(helpButton, "Collab.HelpButton");
            AutomationProperties.SetName(helpButton, "Collaboration Help");
            ToolTip.SetTip(helpButton, "Help (F1)");
            helpButton.Click += (_, _) => HelpWindow.ShowTopic(this, "remote-and-collab", null, "Live Share Collaboration");
            headerGrid.Children.Add(helpButton);
            Grid.SetColumn(helpButton, 1);

            var closeButton = new Button
            {
                Content = "✕",
                Foreground = Brushes.Gray,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                FontSize = 16,
                Padding = new Thickness(5),
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = false
            };
            closeButton.Click += (s, e) => Close();
            headerGrid.Children.Add(closeButton);
            Grid.SetColumn(closeButton, 2);

            mainGrid.Children.Add(headerGrid);
            Grid.SetRow(headerGrid, 0);
            headerGrid.PointerPressed += (s, e) => BeginMoveDrag(e);

            // Inputs Layout
            var inputsStack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 10) };

            // Username field
            var usernameLabel = new TextBlock { Text = "Username:", Foreground = Brushes.Gray, FontSize = 12 };
            _usernameInput = new TextBox
            {
                Text = Environment.UserName,
                Background = new SolidColorBrush(Color.Parse("#161616")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                Padding = new Thickness(8, 4),
                FontSize = 13
            };
            AutomationProperties.SetAutomationId(_usernameInput, "Collab.UsernameInput");
            inputsStack.Children.Add(usernameLabel);
            inputsStack.Children.Add(_usernameInput);

            // Port or IP field
            if (isHost)
            {
                var portLabel = new TextBlock { Text = "Port:", Foreground = Brushes.Gray, FontSize = 12 };
                _connectionInput = new TextBox
                {
                    Text = "5080",
                    Background = new SolidColorBrush(Color.Parse("#161616")),
                    Foreground = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                    Padding = new Thickness(8, 4),
                    FontSize = 13
                };
                AutomationProperties.SetAutomationId(_connectionInput, "Collab.PortInput");
                inputsStack.Children.Add(portLabel);
                inputsStack.Children.Add(_connectionInput);
            }
            else
            {
                var ipLabel = new TextBlock { Text = "Host IP : Port:", Foreground = Brushes.Gray, FontSize = 12 };
                _connectionInput = new TextBox
                {
                    Text = "127.0.0.1:5080",
                    Background = new SolidColorBrush(Color.Parse("#161616")),
                    Foreground = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                    Padding = new Thickness(8, 4),
                    FontSize = 13
                };
                AutomationProperties.SetAutomationId(_connectionInput, "Collab.HostInput");
                inputsStack.Children.Add(ipLabel);
                inputsStack.Children.Add(_connectionInput);
            }

            var tokenLabel = new TextBlock
            {
                Text = isHost ? "Auth Token (optional; auto-generated if blank):" : "Auth Token:",
                Foreground = Brushes.Gray,
                FontSize = 12
            };
            _tokenInput = new TextBox
            {
                Text = "",
                PasswordChar = '•',
                Background = new SolidColorBrush(Color.Parse("#161616")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                Padding = new Thickness(8, 4),
                FontSize = 13
            };
            AutomationProperties.SetAutomationId(_tokenInput, "Collab.TokenInput");
            inputsStack.Children.Add(tokenLabel);
            inputsStack.Children.Add(_tokenInput);

            _errorText = new TextBlock
            {
                Text = "",
                Foreground = Brushes.IndianRed,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                IsVisible = false
            };
            AutomationProperties.SetAutomationId(_errorText, "Collab.ErrorText");
            inputsStack.Children.Add(_errorText);

            mainGrid.Children.Add(inputsStack);
            Grid.SetRow(inputsStack, 1);

            // Footer Buttons
            var buttonStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 12
            };

            var btnSubmit = new Button
            {
                Content = isHost ? "Host" : "Join",
                Width = 80,
                Height = 30,
                Background = new SolidColorBrush(Color.Parse("#7C70F2")),
                Foreground = Brushes.White,
                FontWeight = FontWeight.Medium,
                CornerRadius = new CornerRadius(4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(btnSubmit, "Collab.SubmitButton");
            btnSubmit.PointerEntered += (s, e) => btnSubmit.Background = new SolidColorBrush(Color.Parse("#8E82FF"));
            btnSubmit.PointerExited += (s, e) => btnSubmit.Background = new SolidColorBrush(Color.Parse("#7C70F2"));

            var btnCancel = new Button
            {
                Content = "Cancel",
                Width = 80,
                Height = 30,
                Background = new SolidColorBrush(Color.Parse("#2D2D30")),
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                BorderThickness = new Thickness(1),
                Foreground = Brushes.White,
                FontWeight = FontWeight.Medium,
                CornerRadius = new CornerRadius(4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(btnCancel, "Collab.CancelButton");
            btnCancel.PointerEntered += (s, e) => btnCancel.Background = new SolidColorBrush(Color.Parse("#3E3E42"));
            btnCancel.PointerExited += (s, e) => btnCancel.Background = new SolidColorBrush(Color.Parse("#2D2D30"));

            btnSubmit.Click += (s, e) => TrySubmit();

            btnCancel.Click += (s, e) => Close();

            buttonStack.Children.Add(btnSubmit);
            buttonStack.Children.Add(btnCancel);

            mainGrid.Children.Add(buttonStack);
            Grid.SetRow(buttonStack, 2);

            mainBorder.Child = mainGrid;
            Content = mainBorder;

            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    TrySubmit();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
                else if (e.Key == Key.F1)
                {
                    HelpWindow.ShowTopic(this, "remote-and-collab", null, "Live Share Collaboration");
                    e.Handled = true;
                }
            };
        }

        private void ShowValidationError(string message)
        {
            _errorText.Text = message;
            _errorText.IsVisible = true;
        }

        private void TrySubmit()
        {
            _errorText.IsVisible = false;
            _errorText.Text = "";

            string username = _usernameInput.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(username))
            {
                ShowValidationError("Username cannot be empty.");
                return;
            }

            string connVal = _connectionInput.Text?.Trim() ?? "";
            int parsedPort = 5080;
            string parsedHost = "127.0.0.1";

            if (_isHost)
            {
                if (!int.TryParse(connVal, out parsedPort) || parsedPort < 1 || parsedPort > 65535)
                {
                    ShowValidationError("Port must be a number between 1 and 65535.");
                    return;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(connVal))
                {
                    ShowValidationError("Host IP is required.");
                    return;
                }

                int colonIdx = connVal.IndexOf(':');
                if (colonIdx == 0)
                {
                    ShowValidationError("Host IP is required before ':port'.");
                    return;
                }
                else if (colonIdx > 0)
                {
                    parsedHost = connVal.Substring(0, colonIdx).Trim();
                    string portPart = connVal.Substring(colonIdx + 1).Trim();
                    if (string.IsNullOrWhiteSpace(parsedHost))
                    {
                        ShowValidationError("Host IP is required.");
                        return;
                    }
                    if (!int.TryParse(portPart, out parsedPort) || parsedPort < 1 || parsedPort > 65535)
                    {
                        ShowValidationError("Port must be a number between 1 and 65535.");
                        return;
                    }
                }
                else
                {
                    parsedHost = connVal;
                }
            }

            Username = username;
            AuthToken = _tokenInput.Text?.Trim() ?? "";
            HostIp = parsedHost;
            Port = parsedPort;
            IsCancelled = false;
            Close();
        }
    }
}
