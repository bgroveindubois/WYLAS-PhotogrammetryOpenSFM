using System.Text.Json;
using Wylas.Gnss.Core.Photogrammetry;

namespace Wylas.Gnss.Desktop;

internal sealed partial class PhotogrammetryProjectWindow
{
    private static readonly OpenSfmResourceLimits EngineDefaultResources = new();
    private static readonly JsonSerializerOptions ResourceJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private OpenSfmResourceLimits? resourcePreferences;
    private OpenSfmResourceLimits ActiveResourceLimits
    {
        get
        {
            var limits = OpenSfmResourceLimits.ResolvePreferences(resourcePreferences, OpenSfmResourceLimits.Detect()) ?? EngineDefaultResources;
            return limits.MaximumOperationHours is null && limits.NoOperationTimeLimit is null
                ? limits with { NoOperationTimeLimit = true }
                : limits;
        }
    }

    private string? LoadResourcePreferences()
    {
        try
        {
            resourcePreferences = ReadResourcePreferences(ResourcePreferencesPath());
            return null;
        }
        catch (Exception error) when (IsReviewError(error))
        {
            return $"Photogrammetry resource preferences could not be loaded. The 80% workstation defaults are active. {error.Message}";
        }
    }

    private string ResourcePreferencesPath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            throw new IOException("The per-user Windows application data folder is unavailable.");
        return Path.Combine(local, "WYLAS", standalone ? "Photogrammetry" : "GNSS Suite", "photogrammetry-resources-v1.json");
    }

    private static OpenSfmResourceLimits? ReadResourcePreferences(string path)
    {
        if (!File.Exists(path))
            return null;
        using var input = File.OpenRead(path);
        var loaded = JsonSerializer.Deserialize<OpenSfmResourceLimits>(input, ResourceJson);
        loaded?.Validate();
        return loaded;
    }

    private static void WriteResourcePreferences(string path, OpenSfmResourceLimits? current)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Open(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, current, ResourceJson);
            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            File.Delete(staged);
        }
    }

    internal Task<bool> RunPhotoResourceSmokeAsync(string outputDirectory)
    {
        var capacity = OpenSfmResourceLimits.Detect();
        using var dialog = new ResourceSettingsDialog(null, capacity);
        var defaults = OpenSfmResourceLimits.WorkstationDefaults(capacity);
        var expected = new OpenSfmResourceLimits(1, 2, 640, 1, 25, MaximumOperationHours: 48);
        if (!processingOptions.Enabled || dialog.Preferences is not null || dialog.Limits.MaximumCpuThreads != defaults.MaximumCpuThreads ||
            dialog.Limits.MaximumRamGiB != defaults.MaximumRamGiB || dialog.Limits.GpuOrthoCachePercent != 80 ||
            !dialog.RunSelectionSmoke(this, expected))
            return Task.FromResult(false);
        string fixture = Path.Combine(Path.GetFullPath(outputDirectory), "resource-smoke-v1.json");
        WriteResourcePreferences(fixture, dialog.Preferences);
        resourcePreferences = ReadResourcePreferences(fixture);
        using var dense = new DenseReviewSettingsDialog(null, resourcePreferences?.MaximumGpuImageDimension, null);
        if (!IsHandleCreated || ActiveResourceLimits != expected || dense.Settings.MaximumImageSize != OpenSfmDenseDetailPlanning.DefaultImageSize ||
            !dense.ReadDetailFeedbackForSmoke().Selected.Contains("640 px applied cap", StringComparison.Ordinal))
            return Task.FromResult(false);
        WriteResourcePreferences(fixture, EngineDefaultResources);
        resourcePreferences = ReadResourcePreferences(fixture);
        if (ActiveResourceLimits != EngineDefaultResources with { NoOperationTimeLimit = true })
            return Task.FromResult(false);
        WriteResourcePreferences(fixture, null);
        resourcePreferences = ReadResourcePreferences(fixture);
        return Task.FromResult(resourcePreferences is null && ActiveResourceLimits is { GpuOrthoCachePercent: 80, NoOperationTimeLimit: true });
    }

    private sealed class ResourceSettingsDialog : Form
    {
        private readonly TableLayoutPanel editor;
        private readonly NumericPreference cpu;
        private readonly NumericPreference ram;
        private readonly NumericPreference depthSize;
        private readonly NumericPreference depthJobs;
        private readonly NumericPreference orthoCache;
        private readonly ComboBox operationTime = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill,
            AccessibleName = "Operation time limit" };
        private readonly NumericUpDown operationHours = new() { Minimum = 1, Maximum = OpenSfmResourceLimits.MaximumAllowedOperationHours,
            Width = 74, Anchor = AnchorStyles.Left, AccessibleName = "Operation time limit in hours" };
        private readonly Button apply = new() { Text = "Apply", AutoSize = true, DialogResult = DialogResult.OK };
        private readonly Button cancel = new() { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        private bool useWorkstationDefaults;
        private bool changingSelection;

        private enum TimePolicy { NoLimit, EngineDefaults, CustomLimit }
        private TimePolicy OperationTime => (TimePolicy)operationTime.SelectedIndex;
        private int? SelectedOperationHours => OperationTime == TimePolicy.CustomLimit ? decimal.ToInt32(operationHours.Value) : null;

        public OpenSfmResourceLimits Limits => new(cpu.Selected, ram.Selected, depthSize.Selected, depthJobs.Selected, orthoCache.Selected,
            SelectedOperationHours, NoOperationTimeLimit: OperationTime switch
            {
                TimePolicy.NoLimit => true,
                TimePolicy.EngineDefaults => false,
                _ => null
            });
        public OpenSfmResourceLimits? Preferences
        {
            get
            {
                var current = Limits;
                // An unset time policy uses Studio's default of no elapsed-time limit.
                bool? timePolicy = current.NoOperationTimeLimit == false ? false : null;
                if (!useWorkstationDefaults)
                    return current with { NoOperationTimeLimit = timePolicy };
                return current.MaximumOperationHours is null && timePolicy is null ? null : new(
                    MaximumOperationHours: current.MaximumOperationHours, UseAutomaticWorkstationBudget: true, NoOperationTimeLimit: timePolicy);
            }
        }
        internal event EventHandler? EditorChanged;

        internal bool EditorValid
        {
            get
            {
                try { Preferences?.Validate(); return true; }
                catch (ArgumentOutOfRangeException) { return false; }
            }
        }

        internal Control DetachEditor()
        {
            AcceptButton = null;
            CancelButton = null;
            apply.Visible = false;
            cancel.Visible = false;
            Controls.Remove(editor);
            return editor;
        }

        public ResourceSettingsDialog(OpenSfmResourceLimits? preferences, OpenSfmWorkstationCapacity capacity)
        {
            Text = "Photogrammetry resource limits";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new(720, 445);
            MinimumSize = new(656, 445);
            Font = DesktopTheme.UiFont;
            bool hasCapacity = capacity.TotalRamGiB is double total && double.IsFinite(total) && total > 0;
            int ramMaximum = hasCapacity ? (int)Math.Clamp(capacity.TotalRamGiB!.Value, 1, int.MaxValue) : 4096;
            int logical = Math.Max(1, capacity.LogicalProcessors);
            var defaults = OpenSfmResourceLimits.WorkstationDefaults(capacity);
            useWorkstationDefaults = preferences is null || preferences.UseAutomaticWorkstationBudget;
            var limits = useWorkstationDefaults ? defaults : preferences!;
            cpu = new("Set CPU limit", 1, logical, defaults.MaximumCpuThreads ?? 1, limits.MaximumCpuThreads);
            ram = new("Set RAM budget", 1, ramMaximum, defaults.MaximumRamGiB ?? 1, limits.MaximumRamGiB);
            depthSize = new("Cap dense image size", 320, 3200, 1600, limits.MaximumGpuImageDimension);
            depthJobs = new("Set depth jobs per GPU", 1, 3, 1, limits.GpuDepthJobsPerDevice);
            orthoCache = new("Set ortho GPU cache", 0, 100, OpenSfmResourceLimits.WorkstationDefaultPercent, limits.GpuOrthoCachePercent);
            operationTime.Items.AddRange(["No elapsed-time limit (default)", "Standard engine time limits", "Custom time limit"]);
            SetOperationTime(preferences);
            foreach (var preference in new[] { cpu, ram, depthSize, depthJobs, orthoCache })
            {
                preference.Use.CheckedChanged += (_, _) => ManualPreferenceChanged();
                preference.Value.ValueChanged += (_, _) => ManualPreferenceChanged();
            }
            operationTime.SelectedIndexChanged += (_, _) =>
            {
                operationHours.Enabled = OperationTime == TimePolicy.CustomLimit;
                OperationTimeoutChanged();
            };
            operationHours.ValueChanged += (_, _) => OperationTimeoutChanged();

            var layout = editor = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new(14), ColumnCount = 3 };
            layout.ColumnStyles.Add(new(SizeType.Absolute, 205));
            layout.ColumnStyles.Add(new(SizeType.Absolute, 83));
            layout.ColumnStyles.Add(new(SizeType.Percent, 100));
            string ramInfo = hasCapacity ? FormattableString.Invariant($" · {capacity.TotalRamGiB:0.#} GiB RAM") : "";
            string freeInfo = capacity.AvailableRamGiB is double free ? FormattableString.Invariant($" ({free:0.#} GiB available now)") : "";
            AddAcross(0, $"{logical:N0} logical processors{ramInfo}{freeInfo}", DesktopTheme.TextColor);
            AddAcross(1, "The 80% defaults use the logical CPU count and available RAM, up to installed capacity. Changes here save manual settings for subsequent runs.", DesktopTheme.SecondaryText);
            AddRow(2, cpu, "CPU worker count and process-tree CPU capacity");
            AddRow(3, ram, "GiB of committed memory per worker process tree and stage");
            AddRow(4, depthSize, "Pixels along the longest edge for new Step 2 jobs");
            AddRow(5, depthJobs, "Concurrent GPU depth jobs per device for Step 2");
            AddRow(6, orthoCache, "% of device memory assigned to the Step 3 ortho cache");
            layout.Controls.Add(operationTime, 0, 7);
            layout.Controls.Add(operationHours, 1, 7);
            layout.Controls.Add(new Label { Text = "Hours per engine operation when using a custom limit. You can cancel a run in any mode.",
                AutoSize = true, Anchor = AnchorStyles.Left, MaximumSize = new(340, 0) }, 2, 7);
            AddAcross(8, "The GPU controls bound image work, depth concurrency, and the ortho cache. Other GPU operations use device memory independently.",
                DesktopTheme.SecondaryText);

            var restore = new Button { Text = "Restore 80% defaults", AutoSize = true };
            restore.Click += (_, _) => SetSelection(defaults, workstationDefaults: true);
            var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            actions.Controls.AddRange([cancel, apply, restore]);
            layout.Controls.Add(actions, 0, 9);
            layout.SetColumnSpan(actions, 3);
            Controls.Add(layout);
            AcceptButton = apply;
            CancelButton = cancel;

            void AddAcross(int row, string message, Color color)
            {
                var label = new Label { Text = message, AutoSize = true, ForeColor = color, MaximumSize = new(600, 0), Margin = new(3, 6, 4, 8) };
                layout.Controls.Add(label, 0, row);
                layout.SetColumnSpan(label, 3);
            }

            void AddRow(int row, NumericPreference choice, string description)
            {
                layout.Controls.Add(choice.Use, 0, row);
                layout.Controls.Add(choice.Value, 1, row);
                layout.Controls.Add(new Label { Text = description, AutoSize = true, Anchor = AnchorStyles.Left, MaximumSize = new(340, 0) }, 2, row);
            }
        }

        public bool RunSelectionSmoke(IWin32Window owner, OpenSfmResourceLimits limits)
        {
            Shown += (_, _) => BeginInvoke(() => { SetSelection(limits); apply.PerformClick(); });
            return ShowDialog(owner) == DialogResult.OK;
        }

        private void ManualPreferenceChanged()
        {
            if (changingSelection)
                return;
            useWorkstationDefaults = false;
            EditorChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OperationTimeoutChanged()
        {
            if (!changingSelection)
                EditorChanged?.Invoke(this, EventArgs.Empty);
        }

        private void SetSelection(OpenSfmResourceLimits value, bool workstationDefaults = false)
        {
            changingSelection = true;
            try
            {
                cpu.Set(value.MaximumCpuThreads);
                ram.Set(value.MaximumRamGiB);
                depthSize.Set(value.MaximumGpuImageDimension);
                depthJobs.Set(value.GpuDepthJobsPerDevice);
                orthoCache.Set(value.GpuOrthoCachePercent);
                SetOperationTime(value);
            }
            finally { changingSelection = false; }
            useWorkstationDefaults = workstationDefaults;
            EditorChanged?.Invoke(this, EventArgs.Empty);
        }

        private void SetOperationTime(OpenSfmResourceLimits? value)
        {
            operationHours.Value = value?.MaximumOperationHours ?? 24;
            operationTime.SelectedIndex = (int)(value?.MaximumOperationHours.HasValue == true ? TimePolicy.CustomLimit :
                value?.NoOperationTimeLimit == false ? TimePolicy.EngineDefaults : TimePolicy.NoLimit);
            operationHours.Enabled = OperationTime == TimePolicy.CustomLimit;
        }

        private sealed class NumericPreference
        {
            private readonly int defaultValue;
            public CheckBox Use { get; }
            public NumericUpDown Value { get; }
            public int? Selected => Use.Checked ? decimal.ToInt32(Value.Value) : null;

            public NumericPreference(string label, int min, int max, int defaultValue, int? selected)
            {
                this.defaultValue = defaultValue;
                Use = new() { Text = label, AutoSize = true, Anchor = AnchorStyles.Left };
                Value = new() { Minimum = min, Maximum = max, Width = 74, AccessibleName = label, Anchor = AnchorStyles.Left };
                Use.CheckedChanged += (_, _) => Value.Enabled = Use.Checked;
                Set(selected);
            }

            public void Set(int? selected)
            {
                Value.Value = Math.Clamp(selected ?? defaultValue, Value.Minimum, Value.Maximum);
                Use.Checked = selected.HasValue;
                Value.Enabled = Use.Checked;
            }
        }
    }
}
