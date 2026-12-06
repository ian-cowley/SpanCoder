using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input;

namespace SpanCoder.Shell
{
    public class RenameDialog : Window
    {
        private readonly TextBox _textBox;
        private readonly TextBlock _errorText;
        public string? Result { get; private set; }

        public RenameDialog(string currentName)
        {
            currentName ??= "";
            Title = "Rename Symbol";
            AutomationProperties.SetAutomationId(this, "Rename.Window");
            Width = 360;
            Height = 175;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.Parse("#1E1E1E"));
            Foreground = Brushes.White;
            CanResize = false;

            var mainStack = new StackPanel
            {
                Margin = new Thickness(15),
                Spacing = 8
            };

            var label = new Label
            {
                Content = $"Rename '{currentName}' to:",
                Foreground = Brushes.LightGray,
                FontSize = 13
            };

            _textBox = new TextBox
            {
                Text = currentName,
                Background = new SolidColorBrush(Color.Parse("#2D2D2D")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E3E")),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5),
                SelectionStart = 0,
                SelectionEnd = currentName.Length
            };
            AutomationProperties.SetAutomationId(_textBox, "Rename.Input");

            var buttonStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 10,
                Margin = new Thickness(0, 10, 0, 0)
            };

            var okButton = new Button
            {
                Content = "Rename",
                Width = 85,
                Height = 28,
                Background = new SolidColorBrush(Color.Parse("#0E639C")),
                Foreground = Brushes.White,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(okButton, "Rename.ConfirmButton");
            okButton.Click += (s, e) => Confirm();

            var cancelButton = new Button
            {
                Content = "Cancel",
                Width = 85,
                Height = 28,
                Background = new SolidColorBrush(Color.Parse("#3E3E3E")),
                Foreground = Brushes.White,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(cancelButton, "Rename.CancelButton");
            cancelButton.Click += (s, e) => Close();

            buttonStack.Children.Add(okButton);
            buttonStack.Children.Add(cancelButton);

            _errorText = new TextBlock
            {
                Text = "",
                Foreground = Brushes.IndianRed,
                FontSize = 11,
                IsVisible = false
            };

            mainStack.Children.Add(label);
            mainStack.Children.Add(_textBox);
            mainStack.Children.Add(_errorText);
            mainStack.Children.Add(buttonStack);

            Content = mainStack;

            // Handle pressing Enter or Escape
            _textBox.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    Confirm();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
            };

            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
            };

            // Focus textbox on start
            Opened += (s, e) => _textBox.Focus();
        }

        private void Confirm()
        {
            string candidate = _textBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(candidate))
            {
                _errorText.Text = "Name cannot be empty.";
                _errorText.IsVisible = true;
                return;
            }

            char[] invalidChars = Path.GetInvalidFileNameChars();
            if (candidate.Any(c => char.IsControl(c) || Array.IndexOf(invalidChars, c) >= 0))
            {
                _errorText.Text = "Name contains invalid characters.";
                _errorText.IsVisible = true;
                return;
            }

            _errorText.IsVisible = false;
            _errorText.Text = "";
            Result = candidate;
            Close();
        }
    }
}
