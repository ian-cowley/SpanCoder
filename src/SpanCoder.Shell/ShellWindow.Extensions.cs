using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.Controls.Templates;
using SpanCoder.Contracts;
using System.Buffers;
using Avalonia.Styling;
using Glacier.Desktop.Windowing;


namespace SpanCoder.Shell
{
    public partial class ShellWindow : Window
    {
        public void ConnectExtensions(IExtensionManager extManager)
        {
            _extensionManager = extManager;
            _extensionManager.ExtensionRegistered += (extId, manifest) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var existing = _marketplaceExtensions.FirstOrDefault(x => x.Id == extId);
                    if (existing != null)
                    {
                        existing.IsInstalled = true;
                        _refreshExtensionsListAction?.Invoke();
                    }

                    if (manifest.Settings != null)
                    {
                        foreach (var setting in manifest.Settings)
                        {
                            SettingsManager.RegisterExtensionSetting(setting);
                        }
                    }

                    foreach (var cmd in manifest.Commands)
                    {
                        _commandToExtensionMap[cmd.Id] = extId;
                        if (!_extensionCommands.Any(c => c.Id == cmd.Id))
                        {
                            _extensionCommands.Add(cmd);
                        }
                    }

                    foreach (var menu in manifest.MenuItems)
                    {
                        var command = manifest.Commands.FirstOrDefault(c => c.Id == menu.CommandId);
                        RegisterPluginMenu(extId, menu.CommandId, menu.MenuPath, command.DefaultShortcut);
                    }

                    foreach (var panel in manifest.Panels)
                    {
                        RegisterPluginPanel(extId, panel.Id, panel.Title);
                    }

                    if (manifest.Languages != null)
                    {
                        foreach (var lang in manifest.Languages)
                        {
                            LanguageConfigurationRegistry.Register(lang);
                            TrackExtensionLanguageExt(extId, lang.Extension);
                        }
                    }

                    if (manifest.ToolbarItems != null)
                    {
                        foreach (var tb in manifest.ToolbarItems.OrderBy(t => t.OrderPriority))
                        {
                            _commandToExtensionMap[tb.CommandId] = extId;
                            AddToolbarButton(extId, tb.DisplayName, tb.CommandId, tb.DisplayName);
                        }
                    }

                    if (manifest.StatusBarItems != null)
                    {
                        foreach (var item in manifest.StatusBarItems.OrderBy(i => i.OrderPriority))
                        {
                            RegisterPluginStatusBarItem(extId, item);
                        }
                    }
                    if (manifest.Formatters != null)
                    {
                        foreach (var fmt in manifest.Formatters)
                        {
                            _formattersByFileExtension[fmt] = extId;
                        }
                    }
                });
            };

            _extensionManager.ExtensionUnregistered += (extId) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var existing = _marketplaceExtensions.FirstOrDefault(x => x.Id == extId);
                    if (existing != null)
                    {
                        existing.IsInstalled = false;
                        _refreshExtensionsListAction?.Invoke();
                    }

                    UnregisterExtensionUI(extId);
                    var keysToRemove = _formattersByFileExtension.Where(kvp => kvp.Value == extId).Select(kvp => kvp.Key).ToList();
                    foreach (var key in keysToRemove)
                    {
                        _formattersByFileExtension.TryRemove(key, out _);
                    }
                });
            };

            _extensionManager.PanelContentUpdated += (panelId, content) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    UpdatePluginPanelContent(panelId, content);
                });
            };

            _extensionManager.StatusBarItemUpdated += (extId, itemId, text, tooltip, commandId) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    UpdatePluginStatusBarItem(extId, itemId, text, tooltip, commandId);
                });
            };
        }
        private void TrackExtensionUiElement(string extensionId, Control control)
        {
            if (!_extensionUiElements.TryGetValue(extensionId, out var list))
            {
                list = new List<Control>();
                _extensionUiElements[extensionId] = list;
            }
            list.Add(control);
        }

        private void TrackExtensionKeyBinding(string extensionId, KeyBinding binding)
        {
            if (!_extensionKeyBindings.TryGetValue(extensionId, out var list))
            {
                list = new List<KeyBinding>();
                _extensionKeyBindings[extensionId] = list;
            }
            list.Add(binding);
        }

        private void TrackExtensionPanelId(string extensionId, string panelId)
        {
            if (!_extensionPanelIds.TryGetValue(extensionId, out var list))
            {
                list = new List<string>();
                _extensionPanelIds[extensionId] = list;
            }
            list.Add(panelId);
        }

        private void TrackExtensionLanguageExt(string extensionId, string ext)
        {
            if (!_extensionLanguageExts.TryGetValue(extensionId, out var list))
            {
                list = new List<string>();
                _extensionLanguageExts[extensionId] = list;
            }
            list.Add(ext);
        }

        private void CleanEmptyParentMenus(ItemsControl? parent)
        {
            while (parent is MenuItem parentMenuItem && parentMenuItem.Items.Count == 0)
            {
                var grandParent = parentMenuItem.Parent as ItemsControl;
                if (grandParent != null)
                {
                    grandParent.Items.Remove(parentMenuItem);
                    parent = grandParent;
                }
                else
                {
                    break;
                }
            }
        }

        private void UnregisterExtensionUI(string extensionId)
        {
            SettingsManager.UnregisterExtensionSettings(extensionId);

            _extensionContextMenuItems.RemoveAll(x => x.ExtensionId == extensionId);
            foreach (var pane in _editorPanes)
            {
                pane.Canvas.ExtensionContextMenuItems.RemoveAll(x => x.ExtensionId == extensionId);
            }

            // 1. Remove UI Controls
            if (_extensionUiElements.TryGetValue(extensionId, out var controls))
            {
                foreach (var control in controls)
                {
                    if (control is MenuItem menuItem)
                    {
                        _pluginMenuItemsWithClickHandler.Remove(menuItem);
                        var parent = menuItem.Parent as ItemsControl;
                        if (parent != null)
                        {
                            parent.Items.Remove(menuItem);
                            CleanEmptyParentMenus(parent);
                        }
                    }
                    else if (control is TabItem tabItem)
                    {
                        _sidebarTabControl.Items.Remove(tabItem);
                        if (_sidebarTabControl.SelectedIndex < 0 && _sidebarTabControl.Items.Count > 0)
                        {
                            _sidebarTabControl.SelectedIndex = 0;
                        }
                        UpdateActivityBarSelection(_sidebarTabControl.SelectedIndex);
                    }
                    else if (control is Grid activityGrid && _activityBarPanel.Children.Contains(activityGrid))
                    {
                        var btn = activityGrid.Children.OfType<Button>().FirstOrDefault();
                        if (btn != null) _activityBarButtons.Remove(btn);
                        var ind = activityGrid.Children.OfType<Border>().FirstOrDefault();
                        if (ind != null) _activityBarIndicators.Remove(ind);
                        _activityBarPanel.Children.Remove(activityGrid);
                        UpdateActivityBarSelection(_sidebarTabControl.SelectedIndex);
                    }
                    else if (control is Button button)
                    {
                        _toolbarPanel.Children.Remove(button);
                    }
                    else if (control is Border border && _statusBarExtensionPanel.Children.Contains(border))
                    {
                        _statusBarExtensionPanel.Children.Remove(border);
                    }
                }
                _extensionUiElements.Remove(extensionId);
            }

            var keysToRemove = _extensionStatusBarItems.Where(kv => controls != null && controls.Contains(kv.Value)).Select(kv => kv.Key).ToList();
            foreach (var key in keysToRemove)
            {
                _extensionStatusBarItems.Remove(key);
                _statusBarItemsWithPointerHandlers.Remove(key);
            }

            // 2. Remove KeyBindings
            if (_extensionKeyBindings.TryGetValue(extensionId, out var bindings))
            {
                foreach (var binding in bindings)
                {
                    this.KeyBindings.Remove(binding);
                }
                _extensionKeyBindings.Remove(extensionId);
            }

            // 3. Remove Panel Content mappings
            if (_extensionPanelIds.TryGetValue(extensionId, out var panelIds))
            {
                foreach (var panelId in panelIds)
                {
                    _pluginPanels.Remove(panelId);
                }
                _extensionPanelIds.Remove(extensionId);
            }

            // 4. Unregister language configurations
            if (_extensionLanguageExts.TryGetValue(extensionId, out var exts))
            {
                foreach (var ext in exts)
                {
                    LanguageConfigurationRegistry.Unregister(ext);
                }
                _extensionLanguageExts.Remove(extensionId);
            }

            // 5. Clean commands and mappings
            var commandsToRemove = _extensionCommands.Where(cmd => _commandToExtensionMap.TryGetValue(cmd.Id, out var extId) && extId == extensionId).ToList();
            foreach (var cmd in commandsToRemove)
            {
                _extensionCommands.Remove(cmd);
                _commandToExtensionMap.Remove(cmd.Id);
            }
        }

        private void RegisterPluginMenu(string extensionId, string commandId, string menuPath, string? shortcut)
        {
            var parts = menuPath.Split('/');
            if (parts.Length == 0) return;

            if (parts[0] == "EditorContextMenu")
            {
                var label = parts.Length > 1 ? parts[1] : commandId;
                var item = new TextEditorCanvas.ContextMenuItem
                {
                    Header = label,
                    CommandId = commandId,
                    ExtensionId = extensionId
                };
                _extensionContextMenuItems.Add(item);

                foreach (var pane in _editorPanes)
                {
                    pane.Canvas.ExtensionContextMenuItems.Add(item);
                }
                return;
            }

            ItemsControl currentParent = _mainMenu;
            MenuItem? currentItem = null;
            bool createdLeaf = false;

            for (int i = 0; i < parts.Length; i++)
            {
                var partName = parts[i];
                var existing = currentParent.Items.OfType<MenuItem>().FirstOrDefault(x => (x.Header as string) == partName);
                if (existing == null)
                {
                    currentItem = new MenuItem { Header = partName };
                    currentParent.Items.Add(currentItem);
                    if (i == parts.Length - 1)
                    {
                        createdLeaf = true;
                    }
                }
                else
                {
                    currentItem = existing;
                }
                currentParent = currentItem;
            }

            if (currentItem != null)
            {
                if (createdLeaf && _pluginMenuItemsWithClickHandler.Add(currentItem))
                {
                    currentItem.Tag = commandId;
                    currentItem.Click += (s, e) =>
                    {
                        if (currentItem.Tag is string cmd && !string.IsNullOrEmpty(cmd))
                        {
                            OnCommandInvoked(cmd);
                        }
                    };
                }

                TrackExtensionUiElement(extensionId, currentItem);

                RebuildKeyBindings();
            }
        }

        private void AttachStatusBarItemPointerHandlers(string itemId, Border border)
        {
            if (!_statusBarItemsWithPointerHandlers.Add(itemId))
            {
                return;
            }

            border.PointerEntered += (s, e) => border.Background = new SolidColorBrush(Color.Parse("#3E3E40"));
            border.PointerExited += (s, e) => border.Background = Brushes.Transparent;
            border.PointerPressed += (s, e) =>
            {
                if (border.Tag is string cmdId && !string.IsNullOrEmpty(cmdId))
                {
                    OnCommandInvoked(cmdId);
                }
            };
        }

        private void RegisterPluginStatusBarItem(string extensionId, StatusBarItemDescriptor item)
        {
            if (_extensionStatusBarItems.TryGetValue(item.Id, out var existing))
            {
                _statusBarExtensionPanel.Children.Remove(existing);
                _extensionStatusBarItems.Remove(item.Id);
                _statusBarItemsWithPointerHandlers.Remove(item.Id);
            }

            var textBlock = new TextBlock
            {
                Text = item.Text,
                Foreground = Brushes.LightGray,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0)
            };

            var border = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2),
                Child = textBlock,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (!string.IsNullOrEmpty(item.Tooltip))
            {
                ToolTip.SetTip(border, item.Tooltip);
            }

            if (!string.IsNullOrEmpty(item.CommandId))
            {
                border.Tag = item.CommandId;
                border.Cursor = new Cursor(StandardCursorType.Hand);
                AttachStatusBarItemPointerHandlers(item.Id, border);
            }

            _extensionStatusBarItems[item.Id] = border;
            _statusBarExtensionPanel.Children.Add(border);

            TrackExtensionUiElement(extensionId, border);
        }

        private void UpdatePluginStatusBarItem(string extensionId, string itemId, string text, string tooltip, string commandId)
        {
            if (_extensionStatusBarItems.TryGetValue(itemId, out var border))
            {
                if (border.Child is TextBlock textBlock)
                {
                    textBlock.Text = text;
                }

                if (!string.IsNullOrEmpty(tooltip))
                {
                    ToolTip.SetTip(border, tooltip);
                }

                if (!string.IsNullOrEmpty(commandId))
                {
                    border.Tag = commandId;
                    border.Cursor = new Cursor(StandardCursorType.Hand);
                    AttachStatusBarItemPointerHandlers(itemId, border);
                }
            }
        }

        private void RegisterPluginPanel(string extensionId, string panelId, string title)
        {
            if (_pluginPanels.ContainsKey(panelId)) return;

            var textBlock = new TextBlock
            {
                Foreground = Brushes.LightGray,
                Background = Brushes.Transparent,
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(10),
                FontSize = 12
            };

            var scrollViewer = new ScrollViewer
            {
                Content = textBlock,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            };

            var panelTabHeader = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2)
            };
            panelTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 14,
                Height = 14,
                Data = StreamGeometry.Parse("M19,13 C19,13.55 18.55,14 18,14 H16 V16 C16,16.55 15.55,17 15,17 H13 V19 C13,19.55 12.55,20 12,20 C11.45,20 11,19.55 11,19 V17 H9 C8.45,17 8,16.55 8,16 V14 H6 C5.45,14 5,13.55 5,13 C5,12.45 5.45,12 6,12 H8 V10 C8,9.45 8.45,9 9,9 H11 V7 C11,6.45 11.45,6 12,6 C12.55,6 13,6.45 13,7 V9 H15 C15.55,9 16,9.45 16,10 V12 H18 C18.55,12 19,12.45 19,13 Z"),
                Fill = new SolidColorBrush(Color.Parse("#519ABA")), // Nice plugin blue
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            panelTabHeader.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            var tabItem = new TabItem
            {
                Header = panelTabHeader,
                Content = scrollViewer
            };

            _pluginPanels[panelId] = textBlock;
            _sidebarTabControl.Items.Add(tabItem);
            AddPluginActivityBarButton(extensionId, tabItem, title);

            TrackExtensionUiElement(extensionId, tabItem);
            TrackExtensionPanelId(extensionId, panelId);
        }

        private void AddPluginActivityBarButton(string extensionId, TabItem tabItem, string tooltipText)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var indicator = new Border
            {
                Width = 3,
                Height = 24,
                Background = new SolidColorBrush(Color.Parse("#519ABA")),
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };
            grid.Children.Add(indicator);
            Grid.SetColumn(indicator, 0);
            _activityBarIndicators.Add(indicator);

            var button = new Button
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Width = 40,
                Height = 40,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(button, string.IsNullOrWhiteSpace(tooltipText) ? "Extension Panel" : tooltipText);
            button.Click += (s, e) =>
            {
                int tabIndex = _sidebarTabControl.Items.IndexOf(tabItem);
                if (tabIndex < 0) return;

                bool isCollapsed = _sidebarCol.Width.Value <= 50 || !_sidebarTabControl.IsVisible;
                if (isCollapsed)
                {
                    SetSidebarExpanded(true);
                    _sidebarTabControl.SelectedIndex = tabIndex;
                }
                else if (_sidebarTabControl.SelectedIndex == tabIndex)
                {
                    SetSidebarExpanded(false);
                }
                else
                {
                    _sidebarTabControl.SelectedIndex = tabIndex;
                }

                UpdateActivityBarSelection(_sidebarTabControl.SelectedIndex);
            };

            var iconPath = new Avalonia.Controls.Shapes.Path
            {
                Width = 20,
                Height = 20,
                Data = StreamGeometry.Parse("M19,13 C19,13.55 18.55,14 18,14 H16 V16 C16,16.55 15.55,17 15,17 H13 V19 C13,19.55 12.55,20 12,20 C11.45,20 11,19.55 11,19 V17 H9 C8.45,17 8,16.55 8,16 V14 H6 C5.45,14 5,13.55 5,13 C5,12.45 5.45,12 6,12 H8 V10 C8,9.45 8.45,9 9,9 H11 V7 C11,6.45 11.45,6 12,6 C12.55,6 13,6.45 13,7 V9 H15 C15.55,9 16,9.45 16,10 V12 H18 C18.55,12 19,12.45 19,13 Z"),
                Fill = new SolidColorBrush(Color.Parse("#858585")),
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            button.Content = iconPath;

            grid.Children.Add(button);
            Grid.SetColumn(button, 1);
            _activityBarButtons.Add(button);
            _activityBarPanel.Children.Add(grid);

            TrackExtensionUiElement(extensionId, grid);
        }

        private void UpdatePluginPanelContent(string panelId, string content)
        {
            if (_pluginPanels.TryGetValue(panelId, out var textBlock))
            {
                textBlock.Text = content;
            }
        }

        private class ActionCommand : System.Windows.Input.ICommand
        {
            private readonly Action _action;
            public ActionCommand(Action action) => _action = action;
            public bool CanExecute(object? parameter) => true;
            public void Execute(object? parameter) => _action();
            public event EventHandler? CanExecuteChanged
            {
                add { }
                remove { }
            }
        }
        private void StartMockExtension(string extId, string manifestJson)
        {
            if (_extensionManager == null) return;
            int port = _extensionManager.Port;

            string token = Guid.NewGuid().ToString("N");
            _extensionManager.AddPendingToken(token, extId);

            var cts = new System.Threading.CancellationTokenSource();
            var client = new System.Net.Sockets.TcpClient();

            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await client.ConnectAsync("127.0.0.1", port);
                    var stream = client.GetStream();

                    // 1. Send RegisterExtension message
                    byte[] jsonBytes = System.Text.Encoding.UTF8.GetBytes(manifestJson);
                    byte[] registerBuf = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + token.Length * sizeof(char) + sizeof(int) + jsonBytes.Length];
                    int len = BinaryMessageSerializer.WriteRegisterExtension(registerBuf, token, jsonBytes);
                    await stream.WriteAsync(registerBuf.AsMemory(0, len), cts.Token);
                    await stream.FlushAsync(cts.Token);

                    // 2. Read messages from manager
                    byte[] headerBuf = new byte[BinaryMessageSerializer.HeaderSize];
                    while (!cts.Token.IsCancellationRequested && client.Connected)
                    {
                        int read = await stream.ReadAsync(headerBuf.AsMemory(0, headerBuf.Length), cts.Token);
                        if (read <= 0) break;

                        if (BinaryMessageSerializer.TryParseHeader(headerBuf, out var header))
                        {
                            byte[] payload = new byte[header.Length];
                            Array.Copy(headerBuf, 0, payload, 0, headerBuf.Length);
                            if (header.Length > headerBuf.Length)
                            {
                                int remaining = header.Length - headerBuf.Length;
                                int offset = headerBuf.Length;
                                while (remaining > 0)
                                {
                                    int r = await stream.ReadAsync(payload.AsMemory(offset, remaining), cts.Token);
                                    if (r <= 0) break;
                                    remaining -= r;
                                    offset += r;
                                }
                            }

                            if (header.Type == MessageTypes.ExecuteExtensionCommand)
                            {
                                string cmdId = BinaryMessageSerializer.ParseExecuteExtensionCommand(payload);
                                if (cmdId == "html-preview.show")
                                {
                                    // Send Panel Update with real document content!
                                    string content = await Dispatcher.UIThread.InvokeAsync(() =>
                                    {
                                        if (_activeDocument != null && _activeDocument.Document != null)
                                        {
                                            return GetDocumentText(_activeDocument.Document);
                                        }
                                        return "<h1>No active document</h1><p>Open an HTML file to preview it.</p>";
                                    });

                                    byte[] contentBuf = new byte[BinaryMessageSerializer.HeaderSize + 8 + "html-preview-panel".Length * sizeof(char) + content.Length * sizeof(char)];
                                    int written = BinaryMessageSerializer.WriteUpdateExtensionPanel(contentBuf, "html-preview-panel", content);
                                    
                                    await stream.WriteAsync(contentBuf.AsMemory(0, written), cts.Token);
                                    await stream.FlushAsync(cts.Token);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[MockExtension {extId}] Error: {ex.Message}");
                }
                finally
                {
                    client.Close();
                }
            }, cts.Token);

            _mockExtensionConnections[extId] = (client, cts);
        }

        private void StopMockExtension(string extId)
        {
            if (_mockExtensionConnections.TryGetValue(extId, out var connection))
            {
                connection.Cts.Cancel();
                connection.Client.Close();
                _mockExtensionConnections.Remove(extId);
            }
        }

        private async System.Threading.Tasks.Task SendMockExtensionPanelUpdate(string extId, string panelId, string content)
        {
            if (_mockExtensionConnections.TryGetValue(extId, out var conn) && conn.Client.Connected)
            {
                try
                {
                    var stream = conn.Client.GetStream();
                    byte[] contentBuf = new byte[BinaryMessageSerializer.HeaderSize + 8 + panelId.Length * sizeof(char) + content.Length * sizeof(char)];
                    int written = BinaryMessageSerializer.WriteUpdateExtensionPanel(contentBuf, panelId, content);
                    await stream.WriteAsync(contentBuf.AsMemory(0, written));
                    await stream.FlushAsync();
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[ShellWindow] Failed to send mock panel update: {ex.Message}");
                }
            }
        }

        private void TriggerHtmlPreviewUpdate()
        {
            if (_mockExtensionConnections.ContainsKey("html-preview") && _activeDocument != null && _activeDocument.Document != null)
            {
                string path = _activeDocument.FilePath;
                string ext = System.IO.Path.GetExtension(path) ?? "";
                if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
                {
                    string content = GetDocumentText(_activeDocument.Document);
                    _ = SendMockExtensionPanelUpdate("html-preview", "html-preview-panel", content);
                }
            }
        }

        private void OpenExtensionDetailsPage(MarketplaceExtension item)
        {
            string extUrl = $"extension://{item.Id}";
            var existing = _openDocuments.FirstOrDefault(d => d.FilePath.Equals(extUrl, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                SwitchToDocument(existing);
                return;
            }

            var docView = new ExtensionDocumentView(extUrl);
            var doc = new OpenDocument(_openDocuments.Count + 1000, extUrl, docView);
            
            _openDocuments.Add(doc);
            SwitchToDocument(doc);
        }


        internal Control? CreateExtensionDetailsView(string extId)
        {
            var item = _marketplaceExtensions.FirstOrDefault(x => x.Id == extId);
            if (item == null) return null;

            var scrollViewer = new ScrollViewer
            {
                Background = new SolidColorBrush(Color.Parse("#1E1E1E")),
                Padding = new Thickness(24)
            };

            var mainPanel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 16 };
            scrollViewer.Content = mainPanel;

            var headerPanel = new StackPanel { Spacing = 8 };
            var nameLabel = new TextBlock
            {
                Text = item.Name,
                Foreground = Brushes.White,
                FontWeight = FontWeight.Bold,
                FontSize = 24
            };
            headerPanel.Children.Add(nameLabel);

            var descLabel = new TextBlock
            {
                Text = item.Description,
                Foreground = Brushes.LightGray,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap
            };
            headerPanel.Children.Add(descLabel);

            var metaLabel = new TextBlock
            {
                Text = $"Identifier: {item.Id}  |  Version: 1.0.0  |  Publisher: SpanCoder",
                Foreground = Brushes.Gray,
                FontSize = 11
            };
            headerPanel.Children.Add(metaLabel);

            mainPanel.Children.Add(headerPanel);

            var btnAction = new Button
            {
                Content = item.IsInstalled ? "Uninstall" : "Install",
                Background = item.IsInstalled ? new SolidColorBrush(Color.Parse("#444444")) : new SolidColorBrush(Color.Parse("#0E639C")),
                Foreground = Brushes.White,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Padding = new Thickness(16, 6),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            btnAction.Click += (s, e) =>
            {
                var pluginsDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", item.Id);
                bool hasRealPlugin = System.IO.Directory.Exists(pluginsDir);

                if (item.IsInstalled)
                {
                    if (hasRealPlugin)
                    {
                        if (_extensionManager != null)
                        {
                            _extensionManager.UninstallPlugin(item.Id);
                        }
                        else
                        {
                            UnregisterExtensionUI(item.Id);
                        }
                    }
                    else
                    {
                        StopMockExtension(item.Id);
                        UnregisterExtensionUI(item.Id);
                    }
                    item.IsInstalled = false;
                }
                else
                {
                    if (hasRealPlugin && _extensionManager != null)
                    {
                        _extensionManager.InstallAndLaunchPlugin(pluginsDir);
                        item.IsInstalled = true;
                    }
                    else
                    {
                        StartMockExtension(item.Id, item.ManifestJson);
                        item.IsInstalled = true;
                    }
                }
                
                _refreshExtensionsListAction?.Invoke();
                _activePane.UpdateDocumentView();
            };
            mainPanel.Children.Add(btnAction);

            mainPanel.Children.Add(new Border
            {
                Height = 1,
                Background = new SolidColorBrush(Color.Parse("#3D3D3D")),
                Margin = new Thickness(0, 8)
            });

            var readmePanel = new StackPanel { Spacing = 8 };
            var readmeTitle = new TextBlock
            {
                Text = "Details",
                Foreground = Brushes.White,
                FontWeight = FontWeight.Bold,
                FontSize = 16
            };
            readmePanel.Children.Add(readmeTitle);

            string readmeText = "";
            if (item.Id == "prettier-extension")
            {
                readmeText = "Prettier Formatter Extension registers a formatter for JavaScript (.js), JSON (.json), and CSS (.css) files.\n\n" +
                             "Usage:\n" +
                             "\u2022 Auto-format on save: Enable the 'Format on Save' setting.\n" +
                             "\u2022 Manual format: Use Alt+Shift+F shortcut or click the Format button in the toolbar.\n\n" +
                             "This extension runs out-of-process and communicates with the editor via a local TCP connection.";
            }
            else if (item.Id == "languages-extension")
            {
                readmeText = "Core Languages Support extension registers rich language configurations for Python (.py), C++ (.cpp), Rust (.rs), and Go (.go).\n\n" +
                             "Features:\n" +
                             "\u2022 Rich syntax highlighting (keywords, types, string literals).\n" +
                             "\u2022 Line and block comment toggles.\n" +
                             "\u2022 Status bar integration and toolbar action buttons ('Run Py', 'Cargo Build').\n\n" +
                             "When Language Servers (like rust-analyzer, clangd, pylsp) are available on your system PATH, the Engine will automatically launch them to provide IntelliSense, auto-completion, and diagnostics.";
            }
            else if (item.Id == "html-preview")
            {
                readmeText = "HTML Previewer provides a live, real-time preview of your HTML files directly within the editor.\n\n" +
                             "Usage:\n" +
                             "\u2022 Click 'Show HTML Preview' from the toolbar, context menu, or command palette.\n" +
                             "\u2022 The preview tab will open in the main tab area and update live as you edit your HTML code.";
            }
            else
            {
                readmeText = "Details are not available for this extension.";
            }

            var readmeLabel = new TextBlock
            {
                Text = readmeText,
                Foreground = Brushes.LightGray,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            };
            readmePanel.Children.Add(readmeLabel);
            mainPanel.Children.Add(readmePanel);

            var extSettings = SettingsManager.GetDescriptors()
                .Where(d => d.Id.StartsWith(extId + ".", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (extSettings.Count > 0)
            {
                mainPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.Parse("#3D3D3D")),
                    Margin = new Thickness(0, 8)
                });

                var settingsPanel = new StackPanel { Spacing = 10 };
                var settingsTitle = new TextBlock
                {
                    Text = "Settings",
                    Foreground = Brushes.White,
                    FontWeight = FontWeight.Bold,
                    FontSize = 16
                };
                settingsPanel.Children.Add(settingsTitle);

                foreach (var desc in extSettings)
                {
                    var settingRow = new StackPanel { Spacing = 4 };
                    var settingLabel = new TextBlock
                    {
                        Text = desc.DisplayName,
                        Foreground = Brushes.White,
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold
                    };
                    settingRow.Children.Add(settingLabel);

                    var settingIdLabel = new TextBlock
                    {
                        Text = desc.Id,
                        Foreground = Brushes.Gray,
                        FontSize = 10
                    };
                    settingRow.Children.Add(settingIdLabel);

                    string currentVal = SettingsManager.Get(desc.Id);

                    if (desc.Type == "boolean")
                    {
                        var cb = new CheckBox
                        {
                            IsChecked = currentVal.Equals("true", StringComparison.OrdinalIgnoreCase),
                            Foreground = Brushes.LightGray,
                            Content = "Enabled",
                            Margin = new Thickness(0, 2, 0, 8)
                        };
                        cb.IsCheckedChanged += (s, e) => SettingsManager.Set(desc.Id, cb.IsChecked == true ? "true" : "false");
                        settingRow.Children.Add(cb);
                    }
                    else
                    {
                        var tb = new TextBox
                        {
                            Text = currentVal,
                            Background = new SolidColorBrush(Color.Parse("#252526")),
                            Foreground = Brushes.White,
                            BorderThickness = new Thickness(1),
                            BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                            Width = 400,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Margin = new Thickness(0, 2, 0, 8)
                        };
                        tb.TextChanged += (s, e) => SettingsManager.Set(desc.Id, tb.Text ?? "");
                        settingRow.Children.Add(tb);
                    }

                    settingsPanel.Children.Add(settingRow);
                }
                mainPanel.Children.Add(settingsPanel);
            }

            return scrollViewer;
        }

        private class ExtensionDocumentView : IDocumentView
        {
            public int Id => -999;
            public string FilePath { get; }
            public int GetLineCount() => 1;
            public ReadOnlySpan<char> GetLine(int lineIndex, out bool isContiguous, out char[]? rentedBuffer)
            {
                isContiguous = true;
                rentedBuffer = null;
                return ReadOnlySpan<char>.Empty;
            }
            public long GetLineStart(int lineIndex) => 0;
            public int Length => 0;
            public string GetTextRange(int offset, int length) => "";

            public ExtensionDocumentView(string filePath)
            {
                FilePath = filePath;
            }
        }
    }
}
