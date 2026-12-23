using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PC2MapEditor
{
    /// <summary>Edits the number of people and how they are split into groups.</summary>
    public class PopulationDialog : Form
    {
        private readonly CitySettings settings;
        private readonly NumericUpDown population = CreateInput(CitySettings.MinPopulation, CitySettings.MaxPopulation);
        private readonly NumericUpDown[] shares = CitySettings.Groups.Select(g => CreateInput(0, 100)).ToArray();
        private readonly Label total = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        private readonly Button ok = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };

        public PopulationDialog(string city, CitySettings settings, CitySettings original)
        {
            this.settings = settings;
            Text = "Population of " + city;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10);

            var table = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
            AddRow(table, "Number of people (%)", population);
            for (int i = 0; i < shares.Length; i++) AddRow(table, CitySettings.Groups[i] + " (%)", shares[i]);
            AddRow(table, "Total", total);

            var scale = new Button { Text = "Adjust to 100 %", AutoSize = true };
            var reset = new Button { Text = "Original values", AutoSize = true, Enabled = original != null };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            AddWide(table, new Label { Text = "Applies to new games. Original cities use 180 to 350 % people.", AutoSize = true, Margin = new Padding(3, 8, 3, 8) });
            AddWide(table, CreateButtons(scale, reset));
            AddWide(table, CreateButtons(ok, cancel));
            Controls.Add(table);
            AcceptButton = ok;
            CancelButton = cancel;

            foreach (var s in shares) s.ValueChanged += (sender, e) => UpdateTotal();
            scale.Click += (s, e) => Show(ScaleTo100(Values), (int)population.Value);
            reset.Click += (s, e) => Show(original.Shares, original.Population);
            Show(settings.Shares, settings.Population);
        }

        private int[] Values { get { return shares.Select(s => (int)s.Value).ToArray(); } }

        private static NumericUpDown CreateInput(int min, int max)
        {
            return new NumericUpDown { Minimum = min, Maximum = max, Width = 70, TextAlign = HorizontalAlignment.Right };
        }

        private static FlowLayoutPanel CreateButtons(params Control[] buttons)
        {
            var panel = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
            panel.Controls.AddRange(buttons);
            return panel;
        }

        private static void AddRow(TableLayoutPanel table, string text, Control input)
        {
            table.Controls.Add(new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left });
            table.Controls.Add(input);
        }

        private static void AddWide(TableLayoutPanel table, Control c)
        {
            table.Controls.Add(c);
            table.SetColumnSpan(c, 2);
        }

        private void Show(int[] values, int people)
        {
            for (int i = 0; i < shares.Length; i++) shares[i].Value = Math.Min(100, values[i]);
            population.Value = Math.Max(population.Minimum, Math.Min(population.Maximum, people));
            UpdateTotal();
        }

        private void UpdateTotal()
        {
            // Madrid ships with a total of 99, so unchanged shares are always accepted.
            int sum = Values.Sum();
            bool valid = sum == 100 || Values.SequenceEqual(settings.Shares);
            total.Text = sum + " %" + (valid ? "" : " (must be 100 %)");
            total.ForeColor = valid ? SystemColors.ControlText : Color.Firebrick;
            ok.Enabled = valid;
        }

        /// <summary>Scales the shares so that they add up to exactly 100 (largest remainder method).</summary>
        public static int[] ScaleTo100(int[] values)
        {
            int sum = values.Sum();
            if (sum == 0) return values.Select((v, i) => 100 / values.Length + (i < 100 % values.Length ? 1 : 0)).ToArray();
            int[] result = values.Select(v => v * 100 / sum).ToArray();
            foreach (int i in Enumerable.Range(0, values.Length).OrderByDescending(i => values[i] * 100 % sum).Take(100 - result.Sum()).ToList())
                result[i]++;
            return result;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.OK)
            {
                settings.Shares = Values;
                settings.Population = (int)population.Value;
            }
            base.OnFormClosing(e);
        }
    }
}
