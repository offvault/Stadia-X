namespace StadiaX.ControlCenter;

internal sealed class XboxOutputTestForm : Form
{
    private readonly NativeControlServices _native;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private readonly DataGridView _bridge = CreateGrid("Pad", "Fisico", "Xbox trasmesso", "Ultimi tasti (fisico / trasmesso)");
    private readonly DataGridView _windows = CreateGrid("Slot Windows", "Tasti attivi", "Ultima pressione");
    private readonly DataGridView _sdl = CreateGrid("ID SDL", "Tasti mappati", "Ultima pressione");
    private readonly Label _sdlStatus = CreateStatusLabel();
    private readonly ButtonHistory[] _windowsHistory = new ButtonHistory[XboxInput.SlotCount];
    private readonly Dictionary<int, ButtonHistory> _sdlHistory = new();
    private SdlStadiaReference? _sdlReference;
    private long _nextBridgeRead;

    public XboxOutputTestForm(NativeControlServices native)
    {
        _native = native;
        Text = "Stadia X | Test Xbox";
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(830, 590);
        MinimumSize = new Size(640, 600);
        ShowInTaskbar = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        for (var i = 0; i < 3; i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 3));
        }
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var status = CreateStatusLabel();
        status.Text = "P1-P4 sono i pad del bridge. Gli slot XInput di Windows e gli ID SDL sono indipendenti.";
        layout.Controls.Add(status, 0, 0);
        layout.Controls.Add(CreateSection("Stadia X", _bridge), 0, 1);
        layout.Controls.Add(CreateSection("Windows (XInput)", _windows), 0, 2);
        layout.Controls.Add(CreateSection("Riferimento Moonlight (SDL)", _sdl), 0, 3);
        layout.Controls.Add(_sdlStatus, 0, 4);
        Controls.Add(layout);

        for (var i = 0; i < XboxInput.SlotCount; i++)
        {
            _bridge.Rows.Add($"P{i + 1}", "In attesa", "-", "-");
            _windows.Rows.Add(i.ToString(), "Non connesso", "-");
        }
        _timer.Tick += (_, _) => RefreshInputs();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _sdlReference = SdlStadiaReference.TryOpen(out var status);
        _sdlStatus.Text = status;
        RefreshInputs();
        _timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _sdlReference?.Dispose();
            _sdlReference = null;
        }
        base.Dispose(disposing);
    }

    private void RefreshInputs()
    {
        var now = Environment.TickCount64;
        if (now >= _nextBridgeRead)
        {
            _nextBridgeRead = now + 33;
            RefreshBridgeInputs();
        }

        RefreshXboxInputs();
        if (_sdlReference is { } reference)
        {
            RefreshSdlInputs(reference);
        }
    }

    private void RefreshBridgeInputs()
    {
        var snapshot = _native.ReadControllerTelemetry();
        for (var i = 0; i < _bridge.Rows.Count; i++)
        {
            var pad = snapshot.Controllers.FirstOrDefault(row => row.Index == i + 1);
            var trace = pad is { Active: true } ? pad.CurrentTrace : null;
            var physical = trace is { } current ? FormatPhysical(current.PhysicalButtons) :
                pad is { Active: true } ? "Dati non disponibili" : "In attesa";
            var submitted = trace is null ? "-" : pad?.SentButtons is { } sent ? FormatXbox(sent) :
                trace.Value.SubmittedButtons.HasValue ? "In coda" : "Non inviato";
            var last = pad?.LastPress is { } press
                ? $"{FormatPhysical(press.PhysicalButtons)} / {(pad.LastSentPress is { } sentPress ? FormatXbox(sentPress) : "-")}"
                : "-";
            SetValues(_bridge.Rows[i], physical, submitted, last);
        }
    }

    private void RefreshXboxInputs()
    {
        for (var slot = 0; slot < XboxInput.SlotCount; slot++)
        {
            if (!XboxInput.TryRead(slot, out var report))
            {
                _windowsHistory[slot] = default;
                SetValues(_windows.Rows[slot], "Non connesso", "-");
                continue;
            }
            ref var history = ref _windowsHistory[slot];
            history.Update(report.Buttons);
            SetValues(_windows.Rows[slot], FormatXbox(report.Buttons), FormatLast(history));
        }
    }

    private void RefreshSdlInputs(SdlStadiaReference reference)
    {
        var states = reference.Read().ToArray();
        if (_sdl.Rows.Count != states.Length ||
            states.Where((state, index) => !Equals(_sdl.Rows[index].Cells[0].Value, $"#{state.Id}")).Any())
        {
            _sdl.Rows.Clear();
            foreach (var state in states)
            {
                _sdl.Rows.Add($"#{state.Id}", "-", "-");
            }
            foreach (var id in _sdlHistory.Keys.Except(states.Select(state => state.Id)).ToArray())
            {
                _sdlHistory.Remove(id);
            }
        }
        for (var i = 0; i < states.Length; i++)
        {
            var (id, buttons) = states[i];
            _sdlHistory.TryGetValue(id, out var history);
            history.Update(buttons);
            _sdlHistory[id] = history;
            SetValues(_sdl.Rows[i], FormatXbox(buttons), FormatLast(history));
        }
        if (_sdlStatus.Text != reference.Status)
        {
            _sdlStatus.Text = reference.Status;
        }
    }

    private static string FormatPhysical(uint buttons) => buttons == 0 ? "Riposo" : string.Join(" + ",
        ControllerButtonCatalog.Inputs.Where(input => (buttons & input.Bit) != 0).Select(input => input.DisplayName));

    private static string FormatLast(ButtonHistory history) =>
        history.LastPress == 0 ? "-" : FormatXbox(history.LastPress);

    private static string FormatXbox(ushort buttons) => buttons == 0 ? "Riposo" : string.Join(" + ",
        ControllerButtonCatalog.Outputs.Where(output => (buttons & output.Mask) != 0).Select(output => output.DisplayName));

    private static void SetValues(DataGridViewRow row, string first, string second, string? third = null)
    {
        SetValue(1, first);
        SetValue(2, second);
        if (third is not null)
        {
            SetValue(3, third);
        }

        void SetValue(int column, string value)
        {
            if (!Equals(row.Cells[column].Value, value))
            {
                row.Cells[column].Value = value;
            }
        }
    }

    private static GroupBox CreateSection(string title, DataGridView grid)
    {
        var group = new GroupBox { Text = title, Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 8) };
        group.Controls.Add(grid);
        return group;
    }

    private static Label CreateStatusLabel() => new() { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(4) };

    private static DataGridView CreateGrid(params string[] headings)
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.None,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            ReadOnly = true,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect
        };
        grid.RowTemplate.Height = 24;
        for (var i = 0; i < headings.Length; i++)
        {
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = headings[i],
                FillWeight = i == 0 ? 50 : i == headings.Length - 1 ? 145 : 100,
                MinimumWidth = 60,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        }
        return grid;
    }

    private struct ButtonHistory
    {
        private ushort _current;
        public ushort LastPress { get; private set; }

        public void Update(ushort buttons)
        {
            if ((buttons & ~_current) != 0)
            {
                LastPress = buttons;
            }
            _current = buttons;
        }
    }
}
