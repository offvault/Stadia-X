namespace StadiaX.ControlCenter;

internal static class UiLayoutAudit
{
    public static int Run(AppPaths paths)
    {
        var density = MainForm.IsConstrainedUi()
            ? "constrained"
            : MainForm.IsCompactUi() ? "compact" : "comfortable";
        var scalePercent = DisplayLayout.AuditScalePercent;
        var language = UiLocalization.Current.LanguageCode;
        var reportKey = $"{density}-{language}-dpi{scalePercent}";
        var issues = new HashSet<string>(StringComparer.Ordinal);
        var observations = new List<string> { $"dpi-scale={scalePercent}%" };
        using var form = new MainForm(paths, auditMode: true)
        {
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = Screen.PrimaryScreen?.WorkingArea.Location ?? Point.Empty,
            Opacity = 1
        };
        MainFormRuntimeTuner.ApplyForAudit(form);
        form.Show();
        Application.DoEvents();
        observations.Add($"host-dpi={form.DeviceDpi}");
        Environment.SetEnvironmentVariable("STADIAX_UI_RUNTIME_SCALE_PERCENT", scalePercent.ToString());
        var targetDpi = DisplayLayout.BaseDpi * scalePercent / 100F;
        var simulationScale = targetDpi / Math.Max(DisplayLayout.BaseDpi, form.DeviceDpi);
        var scaledFrameSize = new Size(
            Math.Max(0, (int)Math.Round((form.Width - form.ClientSize.Width) * simulationScale)),
            Math.Max(0, (int)Math.Round((form.Height - form.ClientSize.Height) * simulationScale)));
        if (Math.Abs(simulationScale - 1F) > 0.01F)
        {
            var fonts = CaptureControlFonts(form);
            form.SuspendLayout();
            form.Scale(new SizeF(simulationScale, simulationScale));
            ApplyControlFonts(fonts, simulationScale);
            form.ResumeLayout(performLayout: true);
            Application.DoEvents();
        }

        var auditSurface = CreateAuditSurface(form);
        LayoutTree(auditSurface);
        Application.DoEvents();
        ValidateControllerLiveToolbar(auditSurface, issues);
        var tabs = Descendants(auditSurface).OfType<TabControl>().FirstOrDefault(control => control.TabPages.Count > 0);
        if (tabs is null)
        {
            issues.Add("Main tab control was not created.");
        }
        else
        {
            PopulateDashboardSample(tabs.TabPages["Dashboard"]);
            try
            {
                var snapshotPath = SaveSnapshot(form, auditSurface, tabs, paths, density, reportKey, scaledFrameSize);
                observations.Add($"snapshot={snapshotPath}");
                var hostScalePercent = (int)Math.Round(form.DeviceDpi * 100d / DisplayLayout.BaseDpi);
                if (density == "comfortable" && (scalePercent == 100 || scalePercent == hostScalePercent))
                {
                    observations.AddRange(SaveFeatureSnapshots(auditSurface, tabs, paths).Select(path => $"feature-snapshot={path}"));
                }
            }
            catch (Exception ex)
            {
                observations.Add($"snapshot=unavailable ({ex.GetType().Name}: {Shorten(ex.Message)})");
                AppDiagnosticsLogger.Record(
                    "UI_LAYOUT_SNAPSHOT_WARN",
                    ("density", density),
                    ("exceptionType", ex.GetType().FullName),
                    ("error", ex.ToString()));
            }
            foreach (var logicalSize in AuditSizes(density))
            {
                var requestedSize = AtScale(logicalSize, scalePercent);
                SetAuditSize(form, auditSurface, requestedSize, scaledFrameSize);
                observations.Add($"requested-logical={logicalSize.Width}x{logicalSize.Height} target={requestedSize.Width}x{requestedSize.Height} host-window={form.Width}x{form.Height} virtual-client={auditSurface.ClientSize.Width}x{auditSurface.ClientSize.Height}");

                foreach (TabPage page in tabs.TabPages)
                {
                    tabs.SelectedTab = page;
                    LayoutTree(auditSurface);
                    Application.DoEvents();
                    var scenario = $"{logicalSize.Width}x{logicalSize.Height}@{scalePercent}%/{page.Text}";
                    ValidateTree(auditSurface, scenario, issues);
                    if (page.Name == "Dashboard")
                    {
                        ValidateDashboardCardContents(page, scenario, issues);
                    }
                }
            }

            if (density == "compact" && tabs.TabPages["Dashboard"] is { } dashboard)
            {
                tabs.SelectedTab = dashboard;
                foreach (var dashboardSize in new[] { new Size(800, 680), new Size(1580, 900) })
                {
                    SetAuditSize(form, auditSurface, AtScale(dashboardSize, scalePercent), scaledFrameSize);
                    var scenario = $"{dashboardSize.Width}x{dashboardSize.Height}@{scalePercent}%/{dashboard.Text}";
                    observations.Add($"dashboard-responsive={scenario}");
                    ValidateTree(dashboard, scenario, issues);
                    ValidateDashboardCardContents(dashboard, scenario, issues);
                }
            }
        }

        Directory.CreateDirectory(paths.LogDirectory);
        var reportPath = Path.Combine(paths.LogDirectory, $"ui-layout-audit-{reportKey}.txt");
        var lines = new List<string>
        {
            $"Stadia X UI layout audit: {density} at {scalePercent}%",
            $"Result: {(issues.Count == 0 ? "PASS" : "FAIL")}",
            $"Issues: {issues.Count}",
            "",
            "Scenarios:"
        };
        lines.AddRange(observations.Select(value => "- " + value));
        lines.Add("");
        lines.Add("Findings:");
        lines.AddRange(issues.Count == 0 ? new[] { "- none" } : issues.Select(value => "- " + value));
        File.WriteAllLines(reportPath, lines);

        AppDiagnosticsLogger.Record(
            issues.Count == 0 ? "UI_LAYOUT_AUDIT_PASS" : "UI_LAYOUT_AUDIT_FAIL",
            ("density", density),
            ("language", language),
            ("dpiScale", scalePercent.ToString()),
            ("issues", issues.Count.ToString()),
            ("report", reportPath));
        return issues.Count == 0 ? 0 : 1;
    }

    private static void PopulateDashboardSample(TabPage? page)
    {
        if (page is null)
        {
            return;
        }

        var translate = UiLocalization.Current;
        SetLabel("DashboardSummaryTitle", string.Format(translate.Translate("{0} Stadia controllers detected"), 2));
        SetLabel("DashboardSummaryDetails",
            "Connection: Bluetooth LE through Windows\r\nInput commands: HidSharp HID ready; waiting for reports\r\n" +
            "Virtual output: VIIPER -> usbip-win2 -> Xbox 360 | Rumble commands: HidD_SetFeature\r\n" +
            "Detected 2 | protected 2 | last input 11:25:36");
        for (var slot = 1; slot <= 2; slot++)
        {
            SetLabel($"DashboardP{slot}Name", "Controller gioco compatibile HID");
            SetLabel($"DashboardP{slot}Status", translate.Translate("Ready"));
            SetLabel($"DashboardP{slot}Battery", translate.Translate(slot == 1 ? "Battery: 50%" : "Battery: 11%"));
            SetLabel($"DashboardP{slot}Connection", $"Bluetooth LE through Windows\r\nP{slot} | 01:23:45:67:89:AB");
            if (page.Controls.Find($"DashboardP{slot}BatteryBar", searchAllChildren: true).FirstOrDefault() is ModernProgressBar battery)
            {
                battery.Value = slot == 1 ? 50 : 11;
                battery.ForeColor = slot == 1 ? UiTheme.Accent : UiTheme.Warning;
            }
        }

        void SetLabel(string name, string text)
        {
            if (page.Controls.Find(name, searchAllChildren: true).FirstOrDefault() is Label label)
            {
                label.Text = text;
            }
        }
    }

    private static void ValidateDashboardCardContents(TabPage page, string scenario, ISet<string> issues)
    {
        if (page.Controls.Find("DashboardPadGrid", searchAllChildren: true).FirstOrDefault() is not TableLayoutPanel grid)
        {
            issues.Add($"{scenario}: dashboard pad grid is missing.");
            return;
        }

        var groups = grid.Controls.OfType<GroupBox>()
            .Concat(page.Controls.Find("DashboardOverview", searchAllChildren: true).OfType<GroupBox>());
        foreach (var card in groups)
        {
            foreach (var child in Descendants(card))
            {
                if (child.Parent is { } parent && (child.Height <= 0 || child.Bottom > parent.ClientSize.Height + 2))
                {
                    issues.Add($"{scenario}: {card.Name} clips {Describe(child)} vertically ({child.Bounds} in {parent.ClientSize}).");
                }
                if (child is Label { AutoEllipsis: true } label)
                {
                    ValidateSingleLineText(label, label.Text, label.Font, 2, scenario, issues);
                }
                if (child is CheckBox checkBox)
                {
                    ValidateSingleLineText(checkBox, checkBox.Text, checkBox.Font, 20, scenario, issues);
                }
            }
        }
    }

    private static void ValidateControllerLiveToolbar(Control root, ISet<string> issues)
    {
        var toolbar = Descendants(root)
            .OfType<TableLayoutPanel>()
            .FirstOrDefault(control => control.Name == "ControllerLiveToolbar");
        var selector = Descendants(root)
            .OfType<TableLayoutPanel>()
            .FirstOrDefault(control => control.Name == "ControllerPadSelector");
        if (toolbar is null || selector is null)
        {
            issues.Add("Controller live toolbar or pad selector was not created.");
            return;
        }

        ValidateSingleRow(toolbar, issues);
        ValidateSingleRow(selector, issues);
        ValidateChildrenFit(toolbar, issues);
        ValidateChildrenFit(selector, issues);

        var label = selector.Controls.Find("ControllerPadLabel", false).OfType<Label>().FirstOrDefault();
        if (label is null || string.IsNullOrWhiteSpace(label.Text))
        {
            issues.Add("Controller pad selector label is missing.");
        }

        var combo = selector.Controls.OfType<ComboBox>().FirstOrDefault();
        if (combo is null || combo.SelectedIndex < 0 || string.IsNullOrWhiteSpace(combo.Text))
        {
            issues.Add("Controller pad selector value is missing.");
        }
    }

    private static void ValidateSingleRow(TableLayoutPanel panel, ISet<string> issues)
    {
        if (panel.RowStyles.Count != 1 || panel.RowStyles[0].SizeType != SizeType.Percent)
        {
            issues.Add($"{panel.Name} must use one percentage row to remain aligned at high DPI.");
        }
    }

    private static void ValidateChildrenFit(Control parent, ISet<string> issues)
    {
        const int tolerance = 2;
        foreach (Control child in parent.Controls)
        {
            if (child.Top < -tolerance || child.Bottom > parent.ClientSize.Height + tolerance)
            {
                issues.Add($"{Describe(child)} exceeds {parent.Name} vertically ({child.Bounds} in {parent.ClientSize}).");
            }
        }
    }

    private static string SaveSnapshot(
        Form form,
        Control auditSurface,
        TabControl tabs,
        AppPaths paths,
        string density,
        string reportKey,
        Size frameSize)
    {
        SetAuditSize(form, auditSurface, AtScale(SnapshotSize(density), DisplayLayout.AuditScalePercent), frameSize);
        tabs.SelectedIndex = 0;
        return CaptureSnapshot(auditSurface, paths, $"ui-layout-audit-{reportKey}.png");
    }

    private static IReadOnlyList<string> SaveFeatureSnapshots(Control auditSurface, TabControl tabs, AppPaths paths)
    {
        var targets = new[]
        {
            (Name: "Doctor", File: "ui-layout-audit-comfortable-doctor.png"),
            (Name: "Bluetooth", File: "ui-layout-audit-comfortable-devices.png"),
            (Name: "Windows Native", File: "ui-layout-audit-comfortable-controllers.png"),
            (Name: "Controller Mapping", File: "ui-layout-audit-comfortable-mapping-test.png")
        };
        var pathsWritten = new List<string>();
        foreach (var target in targets)
        {
            var page = tabs.TabPages.Cast<TabPage>().FirstOrDefault(candidate => candidate.Name == target.Name);
            if (page is null)
            {
                continue;
            }

            tabs.SelectedTab = page;
            pathsWritten.Add(CaptureSnapshot(auditSurface, paths, target.File));
        }

        tabs.SelectedIndex = 0;
        return pathsWritten;
    }

    private static string CaptureSnapshot(Control control, AppPaths paths, string fileName)
    {
        LayoutTree(control);
        Application.DoEvents();

        var snapshotPath = Path.Combine(paths.LogDirectory, fileName);
        Directory.CreateDirectory(paths.LogDirectory);
        control.Refresh();
        Application.DoEvents();
        using var bitmap = new Bitmap(Math.Max(1, control.Width), Math.Max(1, control.Height));
        control.DrawToBitmap(bitmap, new Rectangle(Point.Empty, control.Size));
        bitmap.Save(snapshotPath, System.Drawing.Imaging.ImageFormat.Png);
        return snapshotPath;
    }

    private static Panel CreateAuditSurface(Form form)
    {
        var hostedControls = form.Controls.Cast<Control>()
            .Select(control => (Control: control, Index: form.Controls.GetChildIndex(control)))
            .OrderBy(item => item.Index)
            .ToArray();
        var surface = new Panel
        {
            Name = "UiLayoutAuditSurface",
            Location = Point.Empty,
            Size = form.ClientSize,
            BackColor = form.BackColor
        };

        form.SuspendLayout();
        form.Controls.Add(surface);
        foreach (var item in hostedControls)
        {
            surface.Controls.Add(item.Control);
        }
        foreach (var item in hostedControls)
        {
            surface.Controls.SetChildIndex(item.Control, item.Index);
        }
        form.ResumeLayout(performLayout: true);
        return surface;
    }

    private static void SetAuditSize(Form form, Control auditSurface, Size outerSize, Size frameSize)
    {
        form.Size = outerSize;
        auditSurface.Size = new Size(
            Math.Max(1, outerSize.Width - frameSize.Width),
            Math.Max(1, outerSize.Height - frameSize.Height));
        LayoutTree(auditSurface);
        Application.DoEvents();
    }

    private static Size SnapshotSize(string density)
    {
        return density switch
        {
            "constrained" => new Size(1024, 720),
            "comfortable" => new Size(1280, 820),
            _ => new Size(1120, 720)
        };
    }

    private static IReadOnlyList<Size> AuditSizes(string density) => [SnapshotSize(density)];

    private static Size AtScale(Size logical, int percent)
    {
        return new Size(
            Math.Max(1, (int)Math.Round(logical.Width * percent / 100d)),
            Math.Max(1, (int)Math.Round(logical.Height * percent / 100d)));
    }

    private static void ValidateTree(Control root, string scenario, ISet<string> issues)
    {
        foreach (var control in Descendants(root).Where(control => control.Visible && control.Width > 0 && control.Height > 0))
        {
            ValidateBounds(control, scenario, issues);
            switch (control)
            {
                case Button button:
                    ValidateSingleLineText(button, button.Text, button.Font, button.Padding.Horizontal + 8, scenario, issues);
                    break;
                case ModernTabButton tab:
                    using (var selectedFont = new Font(tab.Font, FontStyle.Bold))
                    {
                        ValidateSingleLineText(tab, tab.Text, selectedFont, 12, scenario, issues);
                    }
                    break;
                case Label label when !label.AutoSize:
                    ValidateLabelText(label, scenario, issues);
                    break;
                case GroupBox group:
                    ValidateSingleLineText(group, group.Text, group.Font, 22, scenario, issues);
                    break;
            }
        }
    }

    private static void ValidateBounds(Control control, string scenario, ISet<string> issues)
    {
        var parent = control.Parent;
        if (parent is null ||
            HasAutoScrollAncestor(control) ||
            parent.ClientSize.Width <= 0 ||
            parent.ClientSize.Height <= 0)
        {
            return;
        }

        const int tolerance = 2;
        if (control.Left < -tolerance || control.Top < -tolerance ||
            control.Right > parent.ClientSize.Width + tolerance ||
            control.Bottom > parent.ClientSize.Height + tolerance)
        {
            issues.Add($"{scenario}: {Describe(control)} exceeds {Describe(parent)} bounds ({control.Bounds} in {parent.ClientSize}).");
        }
    }

    private static void ValidateSingleLineText(
        Control control,
        string text,
        Font font,
        int reservedWidth,
        string scenario,
        ISet<string> issues)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var availableWidth = Math.Max(0, control.ClientSize.Width - reservedWidth);
        var measured = TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        if (measured.Width > availableWidth || measured.Height > control.ClientSize.Height + 2)
        {
            issues.Add($"{scenario}: text '{Shorten(text)}' does not fit {Describe(control)} ({measured.Width}x{measured.Height} in {availableWidth}x{control.ClientSize.Height}).");
        }
    }

    private static void ValidateLabelText(Label label, string scenario, ISet<string> issues)
    {
        if (string.IsNullOrWhiteSpace(label.Text))
        {
            return;
        }

        var available = new Size(
            Math.Max(1, label.ClientSize.Width - label.Padding.Horizontal),
            Math.Max(1, label.ClientSize.Height - label.Padding.Vertical));
        var flags = (label.AutoEllipsis ? TextFormatFlags.SingleLine : TextFormatFlags.WordBreak) |
                    TextFormatFlags.NoPadding;
        var measured = TextRenderer.MeasureText(
            label.Text,
            label.Font,
            new Size(available.Width, int.MaxValue),
            flags);
        if (measured.Height > available.Height + 2)
        {
            issues.Add($"{scenario}: label '{Shorten(label.Text)}' needs {measured.Height}px but {available.Height}px is available.");
        }
    }

    private static void LayoutTree(Control control)
    {
        control.PerformLayout();
        foreach (Control child in control.Controls)
        {
            LayoutTree(child);
        }
    }

    private static IReadOnlyList<ControlFont> CaptureControlFonts(Control root)
    {
        return Descendants(root)
            .Select(control =>
            {
                var font = control.Font;
                return new ControlFont(
                    control,
                    font.FontFamily,
                    font.Size,
                    font.Style,
                    font.Unit,
                    font.GdiCharSet,
                    font.GdiVerticalFont);
            })
            .ToArray();
    }

    private static void ApplyControlFonts(IEnumerable<ControlFont> fonts, float scale)
    {
        foreach (var item in fonts)
        {
            item.Control.Font = new Font(
                item.FontFamily,
                Math.Max(4F, item.Size * scale),
                item.Style,
                item.Unit,
                item.GdiCharSet,
                item.GdiVerticalFont);
        }
    }

    private static bool HasAutoScrollAncestor(Control control)
    {
        for (var ancestor = control.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor is ScrollableControl { AutoScroll: true })
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    private static string Describe(Control control)
    {
        return string.IsNullOrWhiteSpace(control.Name) ? control.GetType().Name : $"{control.GetType().Name} '{control.Name}'";
    }

    private static string Shorten(string value)
    {
        value = value.ReplaceLineEndings(" ").Trim();
        return value.Length <= 48 ? value : value[..48] + "...";
    }

    private sealed record ControlFont(
        Control Control,
        FontFamily FontFamily,
        float Size,
        FontStyle Style,
        GraphicsUnit Unit,
        byte GdiCharSet,
        bool GdiVerticalFont);

}
