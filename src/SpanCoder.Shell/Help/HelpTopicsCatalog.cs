using System;
using System.Collections.Generic;
using System.Linq;

namespace SpanCoder.Shell
{
    public static class HelpTopicsCatalog
    {
        private static readonly IReadOnlyList<string> s_categories = new[]
        {
            "Getting Started",
            "Editing & Navigation",
            "Source Control & Build",
            "Debug, Diagnostics & Tools",
            "AI, Extensions & Collab",
            "Customization & Reference"
        };

        private static readonly IReadOnlyList<HelpTopic> s_topics = BuildTopics();

        private static readonly Dictionary<string, HelpTopic> s_topicsById =
            s_topics.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

        public static IReadOnlyList<string> Categories => s_categories;

        public static IReadOnlyList<HelpTopic> AllTopics => s_topics;

        public static HelpTopic GetById(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id) && s_topicsById.TryGetValue(id.Trim(), out var topic))
            {
                return topic;
            }

            return s_topicsById["welcome-tour"];
        }

        public static IReadOnlyList<HelpTopic> Search(string? query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return s_topics;
            }

            string trimmed = query.Trim();
            string[] terms = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (terms.Length == 0)
            {
                return s_topics;
            }

            var scored = new List<(HelpTopic Topic, int Score, int Index)>();
            for (int i = 0; i < s_topics.Count; i++)
            {
                HelpTopic topic = s_topics[i];
                int score = ScoreTopic(topic, trimmed, terms);
                if (score > 0)
                {
                    scored.Add((topic, score, i));
                }
            }

            return scored
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Index)
                .Select(x => x.Topic)
                .ToArray();
        }

        private static int ScoreTopic(HelpTopic topic, string fullQuery, string[] terms)
        {
            int totalScore = 0;

            if (string.Equals(topic.Title, fullQuery, StringComparison.OrdinalIgnoreCase))
            {
                totalScore += 1000;
            }
            else if (topic.Title.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
            {
                totalScore += 300;
            }
            else if (string.Equals(topic.Id, fullQuery, StringComparison.OrdinalIgnoreCase))
            {
                totalScore += 800;
            }

            foreach (string term in terms)
            {
                int termScore = 0;

                if (topic.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    termScore += 100;
                }

                if (ContainsAnyExactOrSubstring(topic.Keywords, term, out bool exactKeyword))
                {
                    termScore += exactKeyword ? 70 : 50;
                }

                if (topic.Summary.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    termScore += 30;
                }

                if (MatchesAnyShortcut(topic.Shortcuts, term))
                {
                    termScore += 20;
                }

                if (MatchesAnySection(topic.Sections, term, out bool headingMatch))
                {
                    termScore += headingMatch ? 12 : 8;
                }

                if (topic.Category.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    termScore += 15;
                }

                if (topic.Id.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    termScore += 25;
                }

                // Multi-word queries require every term to match at least one field.
                if (termScore == 0)
                {
                    return 0;
                }

                totalScore += termScore;
            }

            return totalScore;
        }

        private static bool ContainsAnyExactOrSubstring(IReadOnlyList<string> values, string term, out bool exact)
        {
            exact = false;
            bool matched = false;
            for (int i = 0; i < values.Count; i++)
            {
                string val = values[i];
                if (string.Equals(val, term, StringComparison.OrdinalIgnoreCase))
                {
                    exact = true;
                    return true;
                }
                if (val.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                }
            }
            return matched;
        }

        private static bool MatchesAnyShortcut(IReadOnlyList<HelpShortcutRef> shortcuts, string term)
        {
            for (int i = 0; i < shortcuts.Count; i++)
            {
                HelpShortcutRef s = shortcuts[i];
                if (s.Label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.CommandId.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    s.FallbackShortcut.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool MatchesAnySection(IReadOnlyList<HelpSection> sections, string term, out bool headingMatch)
        {
            headingMatch = false;
            bool bodyMatch = false;

            for (int i = 0; i < sections.Count; i++)
            {
                HelpSection sec = sections[i];
                if (sec.Heading.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    headingMatch = true;
                    return true;
                }
                if (sec.Body.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    bodyMatch = true;
                }
                if (sec.CodeExample != null && sec.CodeExample.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    bodyMatch = true;
                }
                if (sec.Tip != null && sec.Tip.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    bodyMatch = true;
                }
                if (sec.Bullets != null)
                {
                    for (int b = 0; b < sec.Bullets.Count; b++)
                    {
                        if (sec.Bullets[b].Contains(term, StringComparison.OrdinalIgnoreCase))
                        {
                            bodyMatch = true;
                            break;
                        }
                    }
                }
            }

            return bodyMatch;
        }

        private static IReadOnlyList<HelpTopic> BuildTopics() => new[]
        {
            new HelpTopic(
                Id: "welcome-tour",
                Category: "Getting Started",
                Title: "Welcome & Workspace Tour",
                Summary: "Get oriented across SpanCoder IDE v1.1.5: Activity Bar, collapsible Sidebar, multi-pane code canvas, Bottom Tool Panel, and live Status Bar.",
                Illustration: HelpIllustrationKind.WorkspaceOverview,
                IllustrationCaption: "SpanCoder IDE layout: Activity Bar (left), Explorer/Git/Debug/AI Sidebar, Split Editor Canvas, Bottom Tool Panel, and Status Bar.",
                Keywords: new[] { "welcome", "tour", "overview", "workspace", "layout", "activity bar", "sidebar", "status bar", "v1.1.5", "help" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Six Core Workspace Regions",
                        Body: "Every window in SpanCoder follows a deterministic dark-IDE layout designed to keep code centered and diagnostics one keystroke away.",
                        Bullets: new[]
                        {
                            "Top Menu & Quick Toolbar: Access File, Edit, View, Debug, Tools, Collab, Build, and Help plus one-click Line/Block Comment, Hot Reload, Deploy, and extension buttons.",
                            "Activity Bar & Sidebar (Ctrl+B): Switch between Explorer, Source Control, Run and Debug, Extensions, and AI Chat.",
                            "Editor Canvas: High-DPI Skia-backed TextEditorCanvas with tab strip, split-pane handle, inline Find/Replace, and syntax highlighting.",
                            "Bottom Tool Panel (Ctrl+J): Switch between interactive Terminal, Output logs, Find Results, live Performance graphs, and Serial REPL.",
                            "Status Bar: Displays current Git branch, caret Line/Col, UTF-8 encoding, active Language mode, and extension status (such as Py/Cargo)."
                        },
                        Tip: "Press F1 anywhere in the IDE to open the context-aware Help topic for whichever pane, overlay, or dialog currently has focus."
                    ),
                    new HelpSection(
                        Heading: "Focused Coding & Chrome Toggles",
                        Body: "Hide chrome strips temporarily when reading wide diffs or Enter Zen Mode for distraction-free editing.",
                        Bullets: new[]
                        {
                            "Toggle Zen Mode (Ctrl+K, Z) hides Menu Bar, Toolbar, Activity Bar, Sidebar, Bottom Panel, and Status Bar together; pressing the chord again restores them.",
                            "Individual toggles let you keep just the pieces you need: Ctrl+Alt+M (Menu), Ctrl+Alt+T (Toolbar), Ctrl+B (Sidebar), Ctrl+J (Bottom Panel), Ctrl+Alt+S (Status Bar)."
                        }
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Help.Open", "Context Help", "F1"),
                    new HelpShortcutRef("View.CommandPalette", "Command Palette", "Ctrl+Shift+P"),
                    new HelpShortcutRef("View.ToggleSidebar", "Toggle Sidebar", "Ctrl+B"),
                    new HelpShortcutRef("View.ToggleBottomPanel", "Toggle Bottom Panel", "Ctrl+J"),
                    new HelpShortcutRef("View.ToggleZenMode", "Toggle Zen Mode", "Ctrl+K, Z")
                },
                RelatedTopicIds: new[] { "quick-start", "editor-basics", "command-palette", "shortcuts-reference" },
                TryItCommandId: "View.CommandPalette",
                TryItLabel: "Open Command Palette"
            ),

            new HelpTopic(
                Id: "quick-start",
                Category: "Getting Started",
                Title: "Quick Start: Files, Folders & Solutions",
                Summary: "Open individual files, folders, or .sln/.slnx solutions, navigate the Explorer tree, and guard unsaved changes cleanly.",
                Illustration: HelpIllustrationKind.WorkspaceOverview,
                IllustrationCaption: "Explorer file tree with nested folders, .slnx solution/project nodes, dirty (*) tab badges, and Save Changes prompt.",
                Keywords: new[] { "quick start", "open", "file", "folder", "solution", "slnx", "sln", "explorer", "save", "dirty", "tabs" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Opening Codebases",
                        Body: "You can work on a single standalone file, an entire workspace directory, or a .NET solution (.sln or .slnx).",
                        Bullets: new[]
                        {
                            "Use File -> Open (Ctrl+O) to open a single source file into the active editor pane.",
                            "Use File -> Open Folder (Ctrl+Shift+O) to populate the Explorer SidebarFileTree with your directory tree.",
                            "Use File -> Open Solution (Ctrl+Shift+L) to load Solution and Project nodes with C# build, Clean, Add Item, and NuGet context menus."
                        },
                        CodeExample: "# Launch SpanCoder directly into a folder or solution\nSPANCODER_DEFAULT_WORKSPACE=/path/to/workspace SpanCoder.App",
                        Tip: "With a folder open, press Ctrl+Shift+P without typing '>' to jump straight to any file via Quick Open."
                    ),
                    new HelpSection(
                        Heading: "Tabs, Dirty State & Safe Closing",
                        Body: "Modified tabs display a trailing asterisk (*) next to the filename so you never lose edits silently.",
                        Bullets: new[]
                        {
                            "Press Ctrl+S to save the active file; the * indicator clears immediately.",
                            "Closing a modified tab or exiting the IDE with unsaved files opens Save Changes with Save, Don't Save, and Cancel choices.",
                            "Multi-window safe: opening a second SpanCoder instance for a separate solution exits independently without closing other open windows."
                        }
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("File.Open", "Open File", "Ctrl+O"),
                    new HelpShortcutRef("File.OpenFolder", "Open Folder", "Ctrl+Shift+O"),
                    new HelpShortcutRef("File.OpenSolution", "Open Solution", "Ctrl+Shift+L"),
                    new HelpShortcutRef("File.Save", "Save File", "Ctrl+S")
                },
                RelatedTopicIds: new[] { "welcome-tour", "nuget-and-build", "editor-basics", "command-palette" },
                TryItCommandId: "File.OpenFolder",
                TryItLabel: "Open Folder"
            ),

            new HelpTopic(
                Id: "editor-basics",
                Category: "Editing & Navigation",
                Title: "Code Editor, Gutter & Syntax",
                Summary: "Edit source code with custom high-DPI rendering, line numbers, code folding, undo/redo, comments, formatting, and instant zoom.",
                Illustration: HelpIllustrationKind.EditorAndGutter,
                IllustrationCaption: "TextEditorCanvas anatomy: line-number gutter, code-fold chevron, syntax-highlighted tokens, active caret, and UTF-8 / Language status bar.",
                Keywords: new[] { "editor", "gutter", "syntax", "folding", "undo", "redo", "comment", "format", "zoom", "utf-8", "language" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Core Editing & Code Actions",
                        Body: "TextEditorCanvas renders syntax-highlighted code directly via Skia with responsive keyboard navigation and selection.",
                        Bullets: new[]
                        {
                            "Undo / Redo: Ctrl+Z reverses the last edit group and Ctrl+Y restores it.",
                            "Comments: Toggle Line Comment (Ctrl+/) prefixes/unprefixes the current line or selection; Toggle Block Comment (Ctrl+Shift+/) wraps selections.",
                            "Format Document (Alt+Shift+F): Formats the active buffer using the connected language formatter or Prettier extension.",
                            "Code Folding: Click chevron markers in the left gutter to collapse or expand braces and region blocks."
                        },
                        CodeExample: "// Toggle line comment with Ctrl+/\nConsole.WriteLine(\"Hello SpanCoder v1.1.5\");",
                        Tip: "Check the Status Bar at the bottom right to verify file encoding (such as UTF-8) and detected Language mode at a glance."
                    ),
                    new HelpSection(
                        Heading: "Zoom & Font Sizing",
                        Body: "Scale code readability during code reviews or high-DPI presentations without modifying workspace settings.",
                        Bullets: new[]
                        {
                            "Zoom In with Ctrl+= (or Ctrl + Mouse Wheel Up) in +2pt increments.",
                            "Zoom Out with Ctrl+- (or Ctrl + Mouse Wheel Down).",
                            "Reset Zoom cleanly back to default 14pt with Ctrl+0."
                        }
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Edit.Undo", "Undo", "Ctrl+Z"),
                    new HelpShortcutRef("Edit.Redo", "Redo", "Ctrl+Y"),
                    new HelpShortcutRef("Edit.ToggleLineComment", "Line Comment", "Ctrl+/"),
                    new HelpShortcutRef("Edit.ToggleBlockComment", "Block Comment", "Ctrl+Shift+/"),
                    new HelpShortcutRef("Edit.FormatDocument", "Format Document", "Alt+Shift+F")
                },
                RelatedTopicIds: new[] { "split-panes", "find-replace", "lsp-diagnostics", "settings-themes" },
                TryItCommandId: "Edit.FormatDocument",
                TryItLabel: "Format Document"
            ),

            new HelpTopic(
                Id: "split-panes",
                Category: "Editing & Navigation",
                Title: "Split Panes & Multi-Tab Layout",
                Summary: "View two parts of a file side-by-side or stacked vertically, drag the top-right split grip, and keep mirrored buffers synchronized.",
                Illustration: HelpIllustrationKind.SplitPanes,
                IllustrationCaption: "Horizontal and vertical split panes sharing mirrored document tabs with synchronized dirty state.",
                Keywords: new[] { "split", "pane", "horizontal", "vertical", "unsplit", "tabs", "mirror", "drag", "handle" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Creating & Removing Splits",
                        Body: "Divide the editor workspace into independent panes using chord shortcuts, menu commands, or the visual split handle.",
                        Bullets: new[]
                        {
                            "Split Horizontal (Ctrl+E, H) stacks a new editor pane below the active pane.",
                            "Split Vertical (Ctrl+E, V) places a side-by-side editor pane to the right.",
                            "Mouse Drag Split: Grab the split grip near the top-right corner of the tab strip and drag downward or inward to spawn a split.",
                            "Remove Split (Ctrl+E, U) collapses the secondary pane and returns to a single editor view."
                        },
                        Tip: "Remember the two-step chord pattern: press Ctrl+E, release, then press H (horizontal), V (vertical), or U (unsplit)."
                    ),
                    new HelpSection(
                        Heading: "Synchronized Mirrored Buffers",
                        Body: "When the same file is open across split panes, edits and dirty (*) markers stay synchronized so you can edit a method in one pane while reading its callers in the other."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("View.SplitEditorHorizontal", "Split Horizontal", "Ctrl+E, H"),
                    new HelpShortcutRef("View.SplitEditorVertical", "Split Vertical", "Ctrl+E, V"),
                    new HelpShortcutRef("View.UnsplitEditor", "Remove Split", "Ctrl+E, U")
                },
                RelatedTopicIds: new[] { "editor-basics", "find-replace", "git-source-control", "welcome-tour" },
                TryItCommandId: "View.SplitEditorHorizontal",
                TryItLabel: "Split Horizontal"
            ),

            new HelpTopic(
                Id: "find-replace",
                Category: "Editing & Navigation",
                Title: "Find, Replace & Search in Files",
                Summary: "Search inside the current file with live match counters and Aa / ab / .* toggles, or run workspace-wide Find & Replace in Files.",
                Illustration: HelpIllustrationKind.FindAndReplace,
                IllustrationCaption: "Inline Find/Replace overlay (Aa, ab, .*, X of Y counter) paired with workspace Find Results navigation.",
                Keywords: new[] { "find", "replace", "search", "regex", "case", "whole word", "Aa", "ab", ".*", "find in files", "find results" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Inline Find & Replace Overlay",
                        Body: "Press Ctrl+F for Quick Find or Ctrl+H to expand the Replace input inside the active editor pane.",
                        Bullets: new[]
                        {
                            "Match Case (Aa): Toggle case-sensitive matching.",
                            "Whole Word (ab): Require word boundaries around the search term.",
                            "Regular Expression (.*): Match patterns using .NET regular expression syntax.",
                            "Live Match Counter ('X of Y' or 'No results'): Press Enter for Next Match, Shift+Enter for Previous Match, and Escape to close."
                        },
                        CodeExample: "# Example regex search matching TODO/FIXME tags with colon\n\\b(TODO|FIXME):\\s+(.+)",
                        Tip: "Invalid regex syntax never freezes or crashes the overlay; fix the expression in the search box and matches update immediately."
                    ),
                    new HelpSection(
                        Heading: "Workspace Find & Replace in Files",
                        Body: "Search across every file in the opened workspace or solution using Ctrl+Shift+F (Find in Files) or Ctrl+Shift+H (Replace in Files).",
                        Bullets: new[]
                        {
                            "Matches appear in the Find Results bottom panel grouped with line numbers and snippets.",
                            "Clicking any row opens that file (even if currently closed) and jumps the caret directly to the matched line."
                        }
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Edit.Find", "Quick Find", "Ctrl+F"),
                    new HelpShortcutRef("Edit.Replace", "Quick Replace", "Ctrl+H"),
                    new HelpShortcutRef("Edit.FindInFiles", "Find in Files", "Ctrl+Shift+F"),
                    new HelpShortcutRef("Edit.ReplaceInFiles", "Replace in Files", "Ctrl+Shift+H")
                },
                RelatedTopicIds: new[] { "editor-basics", "command-palette", "split-panes", "terminal-output-perf" },
                TryItCommandId: "Edit.Find",
                TryItLabel: "Open Quick Find"
            ),

            new HelpTopic(
                Id: "command-palette",
                Category: "Editing & Navigation",
                Title: "Command Palette & Quick Open",
                Summary: "Jump to any workspace file or execute any IDE, debug, layout, or extension command from a single keyboard-driven palette.",
                Illustration: HelpIllustrationKind.CommandPalette,
                IllustrationCaption: "Unified Command Palette: Files mode by default on Ctrl+Shift+P, or prefix '>' for Actions mode with live shortcuts.",
                Keywords: new[] { "command palette", "quick open", "ctrl+shift+p", "actions", "files", "fuzzy", "filter", "commands" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Two Modes in One Shortcut",
                        Body: "Press Ctrl+Shift+P (or View -> Command Palette) to open the centered palette overlay.",
                        Bullets: new[]
                        {
                            "Files Mode (default): Start typing a filename such as Program.cs to filter workspace files and press Enter to open.",
                            "Actions Mode ('>' prefix): Type '>' at the start of the query (for example '>Toggle' or '>Split') to filter every built-in and extension command.",
                            "Each action row displays its current keybinding on the right so you learn shortcuts as you work."
                        },
                        CodeExample: "# Jump to a file\nProgram.cs\n\n# Execute a command in Actions mode\n>Toggle Zen Mode",
                        Tip: "Press Escape once to dismiss the palette cleanly without affecting open tabs or focus."
                    ),
                    new HelpSection(
                        Heading: "Resilient Empty & Rapid Cycling",
                        Body: "If a filter query matches zero files or commands, pressing Enter is a safe no-op and clearing the query immediately restores candidates."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("View.CommandPalette", "Command Palette / Quick Open", "Ctrl+Shift+P"),
                    new HelpShortcutRef("Help.Shortcuts", "All Shortcuts", "")
                },
                RelatedTopicIds: new[] { "quick-start", "shortcuts-reference", "welcome-tour", "extensions" },
                TryItCommandId: "View.CommandPalette",
                TryItLabel: "Open Command Palette"
            ),

            new HelpTopic(
                Id: "vim-mode",
                Category: "Editing & Navigation",
                Title: "Vim Emulation & Zen Mode",
                Summary: "Edit with modal Vim motions (Normal, Insert, Visual, Command-line) and pair with Zen Mode for distraction-free coding.",
                Illustration: HelpIllustrationKind.VimAndZenMode,
                IllustrationCaption: "Modal Vim status pill (NORMAL / INSERT / VISUAL) combined with zero-chrome Zen Mode canvas.",
                Keywords: new[] { "vim", "modal", "normal", "insert", "visual", "hjkl", "zen mode", "distraction free", "escape" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Vim Emulation Workflow",
                        Body: "Toggle Vim emulation at any time via Ctrl+Alt+V or Tools -> Toggle Vim Emulation without leaving your current buffer.",
                        Bullets: new[]
                        {
                            "Normal Mode: Navigate with h/j/k/l, word jumps (w/b), line bounds (0/$), and line operators (dd, yy, p).",
                            "Insert Mode: Enter with i, a, o, or O; press Escape to return to Normal Mode.",
                            "Ex Commands: Type :w to save or :q to close when in Normal Mode."
                        },
                        Tip: "If you press F1 while Vim mode is active in the editor, Help automatically opens this Vim & Zen guide."
                    ),
                    new HelpSection(
                        Heading: "Distraction-Free Zen Mode",
                        Body: "Combine Vim mode with Zen Mode (Ctrl+K, Z) to strip away menus, toolbars, sidebars, and panels, leaving 100% of the window for code.",
                        Bullets: new[]
                        {
                            "Invoke View -> Appearance -> Toggle Zen Mode or press Ctrl+K, Z.",
                            "Repeat Ctrl+K, Z to restore your prior layout (menu, toolbar, sidebar, bottom panel, and status bar)."
                        }
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Edit.ToggleVim", "Toggle Vim Emulation", "Ctrl+Alt+V"),
                    new HelpShortcutRef("View.ToggleZenMode", "Toggle Zen Mode", "Ctrl+K, Z")
                },
                RelatedTopicIds: new[] { "editor-basics", "welcome-tour", "shortcuts-reference" },
                TryItCommandId: "Edit.ToggleVim",
                TryItLabel: "Toggle Vim Mode"
            ),

            new HelpTopic(
                Id: "git-source-control",
                Category: "Source Control & Build",
                Title: "Git Source Control & Visual Diff",
                Summary: "Inspect modified files, stage or unstage changes, commit with validation, pull updates, and view Myers diffs in GitDiffControl.",
                Illustration: HelpIllustrationKind.GitAndDiff,
                IllustrationCaption: "Source Control sidebar (Stage All, Unstage All, Commit, Pull) paired with side-by-side additions/deletions diff view.",
                Keywords: new[] { "git", "source control", "stage", "unstage", "commit", "pull", "diff", "branch", "gitdiff", "refresh" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Staging, Committing & Branch Status",
                        Body: "Open Source Control from the Activity Bar to manage your repository through GitVersionProvider.",
                        Bullets: new[]
                        {
                            "Branch Name: Displayed continuously in the left Status Bar (or 'No Git' cleanly when outside a repository).",
                            "Stage & Unstage: Use Stage All or Unstage All buttons, including safe unborn-HEAD handling on brand-new repositories.",
                            "Commit Validation: Enter a descriptive commit message and click Commit; empty messages are blocked safely before invoking git.",
                            "Pull & Refresh: Sync upstream changes and refresh working-tree status without blocking the UI thread."
                        },
                        Tip: "Even if the opened workspace is not a Git repository, SpanCoder stays responsive and reports clean status rather than crashing."
                    ),
                    new HelpSection(
                        Heading: "Visual Diff Viewer (gitdiff://)",
                        Body: "Click any changed file in the Source Control list to open a dedicated GitDiffControl tab powered by the Myers diff engine.",
                        Bullets: new[]
                        {
                            "Added lines are highlighted in green and removed lines in red with line numbers.",
                            "Unchanged context lines make large diffs quick to scan."
                        }
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("View.ToggleSidebar", "Toggle Sidebar", "Ctrl+B"),
                    new HelpShortcutRef("File.Save", "Save Before Diff/Commit", "Ctrl+S")
                },
                RelatedTopicIds: new[] { "quick-start", "nuget-and-build", "terminal-output-perf" },
                TryItCommandId: "View.ToggleSidebar",
                TryItLabel: "Toggle Sidebar"
            ),

            new HelpTopic(
                Id: "nuget-and-build",
                Category: "Source Control & Build",
                Title: "Solutions, NuGet & Hot Reload",
                Summary: "Work with .sln/.slnx projects, build or clean targets, manage NuGet packages per project, and trigger Hot Reload.",
                Illustration: HelpIllustrationKind.WorkspaceOverview,
                IllustrationCaption: "Solution Explorer project node menu with Build, Rebuild, Clean, Add Item, and Manage NuGet Packages.",
                Keywords: new[] { "nuget", "build", "rebuild", "clean", "solution", "slnx", "csproj", "hot reload", "packages", "add class" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Project Context Actions & NuGet Manager",
                        Body: "Right-click any .csproj project node beneath a loaded .sln or .slnx solution in the Explorer tree to access project tools.",
                        Bullets: new[]
                        {
                            "Build, Rebuild, and Clean stream compiler diagnostics directly to the Output bottom panel.",
                            "Add -> New Item..., Existing Item..., New Folder..., or Class... scaffolds files cleanly inside the project folder.",
                            "Manage NuGet Packages... opens NuGetManagerWindow for searching packages, inspecting versions, and installing or updating dependencies."
                        },
                        Tip: "If you open the NuGet Manager dialog, press F1 or click its ? button anytime to return straight to this build guide."
                    ),
                    new HelpSection(
                        Heading: "Hot Reload (F4)",
                        Body: "Press F4 or click the Hot Reload toolbar icon to apply supported code changes quickly while iterating."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("File.OpenSolution", "Open Solution", "Ctrl+Shift+L"),
                    new HelpShortcutRef("Build.HotReload", "Hot Reload", "F4")
                },
                RelatedTopicIds: new[] { "quick-start", "debugging-dap", "lsp-diagnostics", "terminal-output-perf" },
                TryItCommandId: "Build.HotReload",
                TryItLabel: "Run Hot Reload"
            ),

            new HelpTopic(
                Id: "debugging-dap",
                Category: "Debug, Diagnostics & Tools",
                Title: "Debugging & DAP Inspection",
                Summary: "Set gutter breakpoints, launch Debug Adapter Protocol sessions, step through execution, and inspect Variables and Call Stack.",
                Illustration: HelpIllustrationKind.DebuggingDap,
                IllustrationCaption: "Run and Debug sidebar (Variables, Call Stack, Breakpoints), floating Debug Toolbar, and red breakpoint gutter dot.",
                Keywords: new[] { "debug", "dap", "breakpoint", "step over", "step into", "step out", "variables", "call stack", "f5", "f10", "f11" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Breakpoints & Execution Controls",
                        Body: "SpanCoder integrates an out-of-process Debug Adapter Protocol (DAP) client through SpanCoder.Engine.",
                        Bullets: new[]
                        {
                            "Click the left gutter margin next to a line number to toggle a red Breakpoint.",
                            "Start / Continue (F5) launches the debug adapter for the active project or continues past a paused frame.",
                            "Step Over (F10), Step Into (F11), Step Out (Shift+F11), and Stop Debugging (Shift+F5) are always safe to invoke even while idle."
                        },
                        Tip: "Use the floating Debug Toolbar or Debug menu while stepping; Variables and Call Stack lists refresh on every stop event."
                    ),
                    new HelpSection(
                        Heading: "Inspecting Variables, Call Stack & Breakpoints",
                        Body: "Open Run and Debug in the Activity Bar to review active locals, navigate stack frames, and manage registered breakpoints across files."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Debug.Start", "Start / Continue", "F5"),
                    new HelpShortcutRef("Debug.Stop", "Stop Debugging", "Shift+F5"),
                    new HelpShortcutRef("Debug.StepOver", "Step Over", "F10"),
                    new HelpShortcutRef("Debug.StepInto", "Step Into", "F11"),
                    new HelpShortcutRef("Debug.StepOut", "Step Out", "Shift+F11")
                },
                RelatedTopicIds: new[] { "nuget-and-build", "lsp-diagnostics", "terminal-output-perf", "hardware-micropython" },
                TryItCommandId: "Debug.Start",
                TryItLabel: "Start Debugging"
            ),

            new HelpTopic(
                Id: "lsp-diagnostics",
                Category: "Debug, Diagnostics & Tools",
                Title: "LSP IntelliSense & Diagnostics",
                Summary: "Get real-time completions, hover types, semantic highlights, and error diagnostics powered by the SpanCoder.Engine LSP host.",
                Illustration: HelpIllustrationKind.EditorAndGutter,
                IllustrationCaption: "LSP diagnostic squiggle underlines, completion popup hints, and real-time Status Bar error/warning counters.",
                Keywords: new[] { "lsp", "intellisense", "autocomplete", "diagnostics", "squiggles", "roslyn", "errors", "warnings", "hover", "engine" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Out-of-Process Language Engine",
                        Body: "SpanCoder keeps typing latency near zero by delegating semantic analysis, completions, and diagnostics to SpanCoder.Engine over IPC.",
                        Bullets: new[]
                        {
                            "C# / .NET files leverage Roslyn analysis when a workspace or solution is loaded.",
                            "Diagnostics render inline beneath offending spans and summarize cleanly in the Status Bar and Output log.",
                            "Autocomplete triggers on member access (.) or typing identifiers so you can accept suggestions with Enter or Tab."
                        },
                        Tip: "Closing SpanCoder automatically terminates its owned SpanCoder.Engine child process so no background analyzer processes linger."
                    ),
                    new HelpSection(
                        Heading: "Ghost Text & Formatting Synergy",
                        Body: "Combine structural LSP completions with AI ghost-text suggestions and Alt+Shift+F formatting for clean, consistent code."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Edit.FormatDocument", "Format Document", "Alt+Shift+F"),
                    new HelpShortcutRef("View.CommandPalette", "Run LSP / View Command", "Ctrl+Shift+P")
                },
                RelatedTopicIds: new[] { "editor-basics", "ai-agent", "debugging-dap", "nuget-and-build" },
                TryItCommandId: "View.CommandPalette",
                TryItLabel: "Open Command Palette"
            ),

            new HelpTopic(
                Id: "terminal-output-perf",
                Category: "Debug, Diagnostics & Tools",
                Title: "Terminal, Output & Performance Graphs",
                Summary: "Run shell commands inside an ANSI-capable PTY terminal, filter build output, jump from Find Results, and monitor live CPU/Memory graphs.",
                Illustration: HelpIllustrationKind.TerminalAndOutput,
                IllustrationCaption: "Bottom Panel tabs: ANSI Terminal PTY, Output log stream, Find Results, live CPU/Memory sparkline Performance graphs, and Serial REPL.",
                Keywords: new[] { "terminal", "pty", "ansi", "output", "performance", "graphs", "cpu", "memory", "bottom panel", "ctrl+j" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Interactive Terminal & Output Panel",
                        Body: "Press Ctrl+J to show or hide the Bottom Tool Panel housing five diagnostic and runtime consoles.",
                        Bullets: new[]
                        {
                            "Terminal: Native pseudo-terminal (ConPTY on Windows, PTY on Linux/macOS) supporting VT/ANSI color sequences and a 1,000-line scrollback buffer.",
                            "Output: Captures build, extension, Git, and diagnostics logs with automatic bounded buffer trimming past 150K characters plus Clear.",
                            "Find Results: Interactive match list from Ctrl+Shift+F that jumps straight to file and line on click."
                        },
                        Tip: "Ctrl+J toggles the Bottom Panel open or closed from anywhere without losing your terminal session."
                    ),
                    new HelpSection(
                        Heading: "Live Performance Graphs",
                        Body: "Switch to the Performance tab to watch rolling CPU utilization (%) and Memory working set (MB) telemetry graphs rendered live as you build, search, or run AI tasks."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("View.ToggleBottomPanel", "Toggle Bottom Panel", "Ctrl+J"),
                    new HelpShortcutRef("Edit.FindInFiles", "Find in Files", "Ctrl+Shift+F")
                },
                RelatedTopicIds: new[] { "find-replace", "debugging-dap", "hardware-micropython", "welcome-tour" },
                TryItCommandId: "View.ToggleBottomPanel",
                TryItLabel: "Toggle Bottom Panel"
            ),

            new HelpTopic(
                Id: "ai-agent",
                Category: "AI, Extensions & Collab",
                Title: "AI Chat Agent & Ghost-Text Completions",
                Summary: "Converse with OpenAI, Gemini, or local Ollama models in the AI Chat sidebar, switch providers, use Clear/Stop, and accept Tab ghost text.",
                Illustration: HelpIllustrationKind.AiAgentAndGhostText,
                IllustrationCaption: "AI Chat sidebar (Model Configuration, Prompt Input, Send/Stop/Clear, YOLO Mode) plus inline Tab ghost-text completion.",
                Keywords: new[] { "ai", "chat", "agent", "openai", "gemini", "ollama", "ghost text", "yolo", "clear", "markdown", "api key" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "AI Chat Sidebar & Providers",
                        Body: "Open AI Chat from the Activity Bar to ask questions, inspect code, or run agentic edits using your preferred backend.",
                        Bullets: new[]
                        {
                            "Providers: Configure OpenAI, Gemini, or local Ollama endpoints inside Settings (Ctrl+,) or the Model Configuration expander.",
                            "Prompt Controls: Empty or whitespace-only prompts are safely ignored; use Stop to cancel an active stream or Clear (AiChat.ClearButton) to reset history.",
                            "Offline Resilience: If no API key is configured, SpanCoder displays a clear inline configuration notice without freezing or crashing the UI.",
                            "YOLO Mode (Auto-Approve): Optional toggle inside AI Chat allowing autonomous tool execution without per-step prompts."
                        },
                        Tip: "API keys entered in Settings (Ctrl+,) are masked in the UI with PasswordChar and stored locally in settings.json."
                    ),
                    new HelpSection(
                        Heading: "Inline Ghost-Text Completions",
                        Body: "When enabled with a configured model, SpanCoder suggests multi-token completions dimmed after your caret; press Tab to accept or keep typing to dismiss."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("File.Settings", "Configure AI Settings", "Ctrl+,"),
                    new HelpShortcutRef("View.ToggleSidebar", "Toggle Sidebar", "Ctrl+B")
                },
                RelatedTopicIds: new[] { "settings-themes", "lsp-diagnostics", "extensions", "welcome-tour" },
                TryItCommandId: "File.Settings",
                TryItLabel: "Configure AI Keys"
            ),

            new HelpTopic(
                Id: "extensions",
                Category: "AI, Extensions & Collab",
                Title: "Extensions System & Built-In Plugins",
                Summary: "Manage marketplace extensions and use built-in HTML Previewer (Ctrl+Shift+V), Prettier formatting, and Languages (Cargo/Py) integration.",
                Illustration: HelpIllustrationKind.ExtensionsSystem,
                IllustrationCaption: "Extensions sidebar filtering built-in plugins (Prettier, Languages, HTML Previewer) wired to Toolbar and Status Bar.",
                Keywords: new[] { "extensions", "plugins", "html preview", "ctrl+shift+v", "prettier", "languages", "cargo", "marketplace" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Built-In Extensions Ready Out of the Box",
                        Body: "SpanCoder ships with three manifest-driven plugins that register toolbar icons, menu items, commands, and status indicators automatically.",
                        Bullets: new[]
                        {
                            "HTML Previewer (Ctrl+Shift+V or View -> Show HTML Preview): Opens a live preview panel for HTML documents.",
                            "Prettier: Provides one-click formatting commands and toolbar integration.",
                            "Languages: Adds Cargo Build toolbar support and a live Py/Cargo status readout in the right Status Bar."
                        },
                        CodeExample: "{\n  \"id\": \"html-preview\",\n  \"commands\": [{ \"id\": \"html-preview.show\", \"defaultShortcut\": \"Ctrl+Shift+V\" }]\n}",
                        Tip: "Open the Extensions sidebar from the Activity Bar to search available plugins by name or capability."
                    ),
                    new HelpSection(
                        Heading: "Manifest Architecture",
                        Body: "Extensions contribute commands, menu paths, toolbar actions, settings schemas, and panels declaratively in JSON manifests without slowing IDE startup."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("html-preview.show", "Show HTML Preview", "Ctrl+Shift+V"),
                    new HelpShortcutRef("View.CommandPalette", "Run Extension Command", "Ctrl+Shift+P")
                },
                RelatedTopicIds: new[] { "command-palette", "editor-basics", "ai-agent", "settings-themes" },
                TryItCommandId: "View.CommandPalette",
                TryItLabel: "Run Extension Command"
            ),

            new HelpTopic(
                Id: "remote-and-collab",
                Category: "AI, Extensions & Collab",
                Title: "Live Collaboration & Remote Sessions",
                Summary: "Host or join CRDT peer editing sessions from the Collab menu with real-time shared cursors and clean disconnect.",
                Illustration: HelpIllustrationKind.RemoteAndCollab,
                IllustrationCaption: "CRDT live collaboration: two concurrent author cursors syncing edits in real time with Host/Join setup dialog.",
                Keywords: new[] { "collab", "collaboration", "crdt", "host", "join", "remote", "session", "cursors", "disconnect" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Hosting & Joining CRDT Sessions",
                        Body: "Use the Collab top-level menu to launch CollabSetupWindow in either Host or Join mode without external SaaS accounts.",
                        Bullets: new[]
                        {
                            "Host Collaboration Session (Collab -> Host Collaboration Session): Starts a session listener on your chosen port and generates a connection token.",
                            "Join Collaboration Session (Collab -> Join Collaboration Session): Connects to a peer's host address, port, and session token.",
                            "Disconnect Session (Collab -> Disconnect Session): Cleanly closes active peer sockets and clears remote cursor overlays."
                        },
                        Tip: "Conflict-Free Replicated Data Types (CRDT) merge concurrent edits deterministically even when peers type at the same time."
                    ),
                    new HelpSection(
                        Heading: "Remote Diagnostics & Safe Timeouts",
                        Body: "Connection validation and peer synchronization run asynchronously so unreachable hosts report clear feedback without stalling UI input."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Collab.Host", "Host Collaboration Session", ""),
                    new HelpShortcutRef("Collab.Join", "Join Collaboration Session", ""),
                    new HelpShortcutRef("Collab.Disconnect", "Disconnect Session", "")
                },
                RelatedTopicIds: new[] { "split-panes", "terminal-output-perf", "ai-agent" },
                TryItCommandId: "Collab.Host",
                TryItLabel: "Host Session"
            ),

            new HelpTopic(
                Id: "hardware-micropython",
                Category: "AI, Extensions & Collab",
                Title: "Hardware Deploy, UF2 & Serial REPL",
                Summary: "Configure embedded targets (Ctrl+Shift+D), deploy builds (F6), flash MicroPython .uf2 bootloaders, and interact over Serial REPL.",
                Illustration: HelpIllustrationKind.HardwareAndUf2,
                IllustrationCaption: "Microcontroller toolchain: Hardware Debug Config, 512-byte UF2 bootloader blocks, auto-detected COM/tty ports, and Serial REPL.",
                Keywords: new[] { "hardware", "micropython", "uf2", "serial", "repl", "com", "uart", "deploy", "pico", "flash", "bootloader" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Hardware Debug Config & UF2 Flashing",
                        Body: "Develop and deploy embedded firmware from one workspace using Tools -> Hardware Debug Configuration (Ctrl+Shift+D) and Build -> Deploy to Hardware (F6).",
                        Bullets: new[]
                        {
                            "Hardware Deploy Dialog: Select board target, serial port, and deploy pipeline cleanly without blocking the UI thread.",
                            "Install MicroPython (UF2): Packages 512-byte UF2 bootloader blocks onto mounted RPI-RP2 / UF2 bootloader drives.",
                            "Deploy to Hardware (F6): Uploads project artifacts directly to the configured device target."
                        },
                        Tip: "Press F1 inside Hardware Deploy or Install MicroPython dialogs to jump directly back to this Hardware reference."
                    ),
                    new HelpSection(
                        Heading: "Interactive Serial REPL Bottom Tab",
                        Body: "Open the Serial REPL tab in the Bottom Panel (Ctrl+J) to auto-detect ports, pick baud rates, inspect device output, and send interactive REPL lines.",
                        Bullets: new[]
                        {
                            "Auto-detect probes run safely off the UI thread so unresponsive COM/tty ports never freeze SpanCoder.",
                            "Disconnecting or switching panels cleanly disposes serial streams and cancellation tokens."
                        }
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Tools.HardwareConfig", "Hardware Debug Config", "Ctrl+Shift+D"),
                    new HelpShortcutRef("Build.DeployToHardware", "Deploy to Hardware", "F6"),
                    new HelpShortcutRef("View.ToggleBottomPanel", "Toggle Bottom Panel", "Ctrl+J")
                },
                RelatedTopicIds: new[] { "terminal-output-perf", "debugging-dap", "nuget-and-build" },
                TryItCommandId: "Tools.HardwareConfig",
                TryItLabel: "Open Hardware Config"
            ),

            new HelpTopic(
                Id: "shortcuts-reference",
                Category: "Customization & Reference",
                Title: "Keyboard Shortcuts Reference",
                Summary: "Browse every registered SpanCoder shortcut dynamically -- including custom overrides saved via KeybindingsManager.",
                Illustration: HelpIllustrationKind.Keybindings,
                IllustrationCaption: "Live Keybindings reference syncing GeneratedCommandRegistry commands with user overrides in keybindings.json.",
                Keywords: new[] { "shortcuts", "keybindings", "hotkeys", "keyboard", "chord", "keybindings.json", "customize", "reference", "f1" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Live Keybinding Resolution",
                        Body: "All shortcut pills shown across SpanCoder Help and menus read live from KeybindingsManager, reflecting any remappings you save in Settings.",
                        Bullets: new[]
                        {
                            "Single-chord shortcuts such as F1 (Help Center), Ctrl+Shift+P (Command Palette), Ctrl+F (Quick Find), and F5 (Start Debugging) execute immediately.",
                            "Two-step chords such as Ctrl+E, H (Split Horizontal) and Ctrl+K, Z (Zen Mode) wait cleanly for the second key.",
                            "Custom bindings persist to keybindings.json and override defaults without modifying application binaries."
                        },
                        Tip: "Scroll down below this section to inspect the complete live table of every registered command and its current shortcut."
                    ),
                    new HelpSection(
                        Heading: "Remapping Keys in Settings",
                        Body: "Open Settings (Ctrl+,) and select the Keyboard Shortcuts category to search commands and assign custom key combinations."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("Help.Open", "Open Help Center", "F1"),
                    new HelpShortcutRef("File.Settings", "Customize Keybindings", "Ctrl+,"),
                    new HelpShortcutRef("View.CommandPalette", "Command Palette", "Ctrl+Shift+P")
                },
                RelatedTopicIds: new[] { "settings-themes", "command-palette", "welcome-tour", "vim-mode" },
                TryItCommandId: "File.Settings",
                TryItLabel: "Customize Keybindings"
            ),

            new HelpTopic(
                Id: "settings-themes",
                Category: "Customization & Reference",
                Title: "Settings, Fonts & Themes",
                Summary: "Customize editor font family and size, tab width, theme appearance (Dark / Light), AI provider keys, and workspace preferences.",
                Illustration: HelpIllustrationKind.Keybindings,
                IllustrationCaption: "Settings window categories: General, Editor, Theme, AI Providers (masked keys), and Keyboard Shortcuts persisted to settings.json.",
                Keywords: new[] { "settings", "options", "themes", "dark", "light", "font", "fontfamily", "fontsize", "settings.json", "preferences" },
                Sections: new[]
                {
                    new HelpSection(
                        Heading: "Editor Typography & Cross-Platform Fonts",
                        Body: "Open Settings with Ctrl+, (or Tools -> Options) to configure editor behavior and appearance.",
                        Bullets: new[]
                        {
                            "editor.fontFamily & editor.fontSize: Pick your preferred monospace font; on Linux systems missing Consolas, SpanCoder automatically discovers valid system TTF monospace fonts (such as Adwaita Mono or DejaVu Sans Mono).",
                            "Indentation & Wrap: Configure tab size, insert spaces, and line-wrap preferences per workspace.",
                            "Instant Persistence: Saving updates settings.json and applies font/layout changes immediately across open panes."
                        },
                        CodeExample: "{\n  \"editor.fontFamily\": \"Consolas\",\n  \"editor.fontSize\": 14,\n  \"workbench.theme\": \"Dark\"\n}",
                        Tip: "If you prefer the keyboard, type '>Options' in the Command Palette or press Ctrl+, from any editor pane."
                    ),
                    new HelpSection(
                        Heading: "Dark & Light Themes plus Chrome Layout",
                        Body: "Switch workbench.theme between Dark and Light in Settings to recolor top menus, toolbars, sidebars, and status strips, or combine with View -> Appearance toggles for minimalist layouts."
                    )
                },
                Shortcuts: new[]
                {
                    new HelpShortcutRef("File.Settings", "Open Settings", "Ctrl+,"),
                    new HelpShortcutRef("View.ToggleMenu", "Toggle Menu Bar", "Ctrl+Alt+M"),
                    new HelpShortcutRef("View.ToggleToolbar", "Toggle Toolbar", "Ctrl+Alt+T"),
                    new HelpShortcutRef("View.ToggleStatusBar", "Toggle Status Bar", "Ctrl+Alt+S")
                },
                RelatedTopicIds: new[] { "shortcuts-reference", "ai-agent", "editor-basics", "welcome-tour" },
                TryItCommandId: "File.Settings",
                TryItLabel: "Open Settings"
            )
        };
    }
}
