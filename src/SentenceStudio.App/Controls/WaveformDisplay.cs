using System.Windows.Input;

namespace SentenceStudio.Controls;

/// <summary>
/// The original's Shared/WaveformDisplay: <see cref="WaveformData"/> drawn as 80 bars, the played part in the accent
/// colour, a play head at <see cref="CurrentPosition"/> (0..1), and the elapsed / total time underneath. A tap on the
/// bars runs <see cref="PositionChangedCommand"/> with the tapped fraction of the clip (only when it has a duration).
/// </summary>
public class WaveformDisplay : ContentView
{
    public static readonly BindableProperty DurationProperty = BindableProperty.Create(nameof(Duration), typeof(TimeSpan), typeof(WaveformDisplay), TimeSpan.Zero, propertyChanged: Changed);
    public static readonly BindableProperty CurrentPositionProperty = BindableProperty.Create(nameof(CurrentPosition), typeof(double), typeof(WaveformDisplay), 0.0, propertyChanged: Changed);
    public static readonly BindableProperty WaveformDataProperty = BindableProperty.Create(nameof(WaveformData), typeof(float[]), typeof(WaveformDisplay), null, propertyChanged: (b, _, n) => ((WaveformDisplay)b).SetData((float[]?)n));
    public static readonly BindableProperty PositionChangedCommandProperty = BindableProperty.Create(nameof(PositionChangedCommand), typeof(ICommand), typeof(WaveformDisplay));

    public TimeSpan Duration { get => (TimeSpan)this.GetValue(DurationProperty); set => this.SetValue(DurationProperty, value); }
    public double CurrentPosition { get => (double)this.GetValue(CurrentPositionProperty); set => this.SetValue(CurrentPositionProperty, value); }
    public float[]? WaveformData { get => (float[]?)this.GetValue(WaveformDataProperty); set => this.SetValue(WaveformDataProperty, value); }
    public ICommand? PositionChangedCommand { get => (ICommand?)this.GetValue(PositionChangedCommandProperty); set => this.SetValue(PositionChangedCommandProperty, value); }

    const int BarCount = 80;
    readonly BarsDrawable drawable = new();
    readonly GraphicsView graphics;
    readonly Label elapsed = new() { Style = AppStyle("Caption2") };
    readonly Label total = new() { Style = AppStyle("Caption2"), HorizontalOptions = LayoutOptions.End };

    public WaveformDisplay()
    {
        this.graphics = new GraphicsView { Drawable = this.drawable, HeightRequest = 60 };
        var tap = new TapGestureRecognizer();
        tap.Tapped += this.OnTapped;
        this.graphics.GestureRecognizers.Add(tap);

        var times = new Grid { ColumnDefinitions = [new(GridLength.Star), new(GridLength.Star)] };
        times.Add(this.elapsed, 0);
        times.Add(this.total, 1);

        var border = new Border
        {
            Padding = new Thickness(12),
            StrokeThickness = 0,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 10 },
            Content = new VerticalStackLayout { Spacing = 4, Children = { this.graphics, times } }
        };
        border.SetAppThemeColor(BackgroundColorProperty, AppColor("SurfaceAlt"), AppColor("SurfaceAltDark"));
        this.Content = border;
        this.Refresh();
    }

    static void Changed(BindableObject b, object o, object n) => ((WaveformDisplay)b).Refresh();

    void SetData(float[]? data)
    {
        this.drawable.Bars = Downsample(data, BarCount);
        this.Refresh();
    }

    void Refresh()
    {
        var dark = Microsoft.Maui.Controls.Application.Current?.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;
        this.drawable.Position = Math.Clamp(this.CurrentPosition, 0, 1);
        this.drawable.BarColor = AppColor(dark ? "TextTertiaryDark" : "TextTertiary");
        this.drawable.PlayedColor = AppColor(dark ? "AccentDark" : "Accent");
        this.drawable.HeadColor = AppColor(dark ? "PrimaryDark" : "Primary");
        this.elapsed.Text = Format(this.drawable.Position * this.Duration.TotalSeconds);
        this.total.Text = Format(this.Duration.TotalSeconds);
        this.graphics.Invalidate();
    }

    void OnTapped(object? sender, TappedEventArgs e)
    {
        var point = e.GetPosition(this.graphics);
        var width = this.graphics.Width;
        if (point is null || width <= 0 || this.Duration <= TimeSpan.Zero)
            return;

        var fraction = Math.Clamp(point.Value.X / width, 0, 1);
        if (this.PositionChangedCommand?.CanExecute(fraction) == true)
            this.PositionChangedCommand.Execute(fraction);
    }

    static float[]? Downsample(float[]? data, int count)
    {
        if (data is null || data.Length == 0)
            return null;

        var result = new float[count];
        var perBar = (float)data.Length / count;
        for (var i = 0; i < count; i++)
        {
            var start = (int)(i * perBar);
            var end = Math.Min((int)((i + 1) * perBar), data.Length);
            var sum = 0f;
            for (var j = start; j < end; j++)
                sum += Math.Abs(data[j]);
            result[i] = end > start ? sum / (end - start) : 0;
        }

        var max = result.Max();
        if (max > 0)
        {
            for (var i = 0; i < result.Length; i++)
                result[i] /= max;
        }
        return result;
    }

    static string Format(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss\.f") : ts.ToString(@"m\:ss\.f");
    }

    static Style? AppStyle(string key)
        => Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true ? value as Style : null;

    static Color AppColor(string key)
        => Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c ? c : Colors.Gray;

    sealed class BarsDrawable : IDrawable
    {
        public float[]? Bars { get; set; }
        public double Position { get; set; }
        public Color BarColor { get; set; } = Colors.Gray;
        public Color PlayedColor { get; set; } = Colors.Orange;
        public Color HeadColor { get; set; } = Colors.Blue;

        public void Draw(ICanvas canvas, RectF rect)
        {
            var count = this.Bars?.Length ?? 60;
            const float gap = 2f;
            var barWidth = Math.Max(2f, (rect.Width - gap * (count - 1)) / count);
            for (var i = 0; i < count; i++)
            {
                var level = this.Bars is null ? 0.2f : Math.Max(0.04f, this.Bars[i]);
                var height = rect.Height * level;
                var x = rect.Left + i * (barWidth + gap);
                var played = this.Bars != null && (double)i / count <= this.Position;
                canvas.FillColor = played ? this.PlayedColor : this.BarColor;
                canvas.FillRoundedRectangle(x, rect.Center.Y - height / 2, barWidth, height, 1);
            }

            var headX = rect.Left + (float)(this.Position * rect.Width);
            canvas.FillColor = this.HeadColor;
            canvas.FillRectangle(headX - 1, rect.Top, 2, rect.Height);
        }
    }
}
