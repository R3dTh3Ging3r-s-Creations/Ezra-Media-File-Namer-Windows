namespace Ezra.App;
internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 3 && args[0] == "--render-preview")
        {
            using var preview = new MainForm(false);
            preview.StartPosition = FormStartPosition.Manual;
            preview.Location = new Point(-30000, -30000);
            preview.Show();
            preview.LoadPreview(Catalog.LoadPlan(args[1]));
            Application.DoEvents();
            using var bitmap = new Bitmap(preview.Width, preview.Height);
            preview.DrawToBitmap(bitmap, new Rectangle(Point.Empty, preview.Size));
            bitmap.Save(args[2]);
            IEnumerable<Control> Descendants(Control control) => control.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));
            var states = Descendants(preview).OfType<ComboBox>().Select(c => new { c.SelectedIndex, c.Text, Count = c.Items.Count, Items = c.Items.Cast<object>().ToArray() }).ToList();
            File.WriteAllText(Path.ChangeExtension(args[2], ".json"), System.Text.Json.JsonSerializer.Serialize(states));
            preview.Close();
            return;
        }
        Application.Run(new MainForm());
    }
}
