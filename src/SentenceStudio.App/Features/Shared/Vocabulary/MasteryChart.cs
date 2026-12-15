namespace SentenceStudio.Features.Shared.Vocabulary;

/// <summary>A word's mastery after one practice attempt (0-1) and whether the attempt was correct.</summary>
public sealed record MasteryChartPoint(float Mastery, bool WasCorrect);

/// <summary>
/// The original word page's mastery-over-time SVG: a line through each attempt's mastery, a dot per attempt (correct or
/// incorrect) and the dashed Known (85%) line. Bind <see cref="Points"/>.
/// </summary>
public class MasteryChart : GraphicsView
{
    public static readonly BindableProperty PointsProperty = BindableProperty.Create(
        nameof(Points), typeof(IReadOnlyList<MasteryChartPoint>), typeof(MasteryChart), Array.Empty<MasteryChartPoint>(),
        propertyChanged: (b, _, _) => ((MasteryChart)b).Invalidate());

    public IReadOnlyList<MasteryChartPoint> Points
    {
        get => (IReadOnlyList<MasteryChartPoint>)this.GetValue(PointsProperty);
        set => this.SetValue(PointsProperty, value);
    }

    public MasteryChart()
    {
        this.HeightRequest = 120;
        this.Drawable = new ChartDrawable(this);
    }

    static Color Resource(string key, Color fallback) =>
        Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c ? c : fallback;

    sealed class ChartDrawable(MasteryChart owner) : IDrawable
    {
        public void Draw(ICanvas canvas, RectF rect)
        {
            const float padX = 8f, padY = 8f;
            var points = owner.Points;
            var w = rect.Width - padX * 2;
            var h = rect.Height - padY * 2;
            var dark = Microsoft.Maui.Controls.Application.Current?.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;

            var primary = Resource("Primary", Colors.SteelBlue);
            var success = Resource("Success", Colors.SeaGreen);
            var danger = Resource("Danger", Colors.IndianRed);
            var grid = Resource(dark ? "BorderDark" : "Border", Colors.LightGray);

            float Y(float mastery) => padY + h * (1f - mastery);

            // Known threshold (85%)
            canvas.StrokeColor = success;
            canvas.StrokeSize = 1;
            canvas.StrokeDashPattern = [4, 4];
            canvas.DrawLine(padX, Y(0.85f), padX + w, Y(0.85f));
            canvas.StrokeDashPattern = null;

            canvas.StrokeColor = grid;
            canvas.DrawLine(padX, Y(0f), padX + w, Y(0f));

            if (points.Count == 0)
                return;

            float X(int i) => points.Count == 1 ? padX + w / 2 : padX + w * i / (points.Count - 1);

            var path = new PathF();
            path.MoveTo(X(0), Y(points[0].Mastery));
            for (var i = 1; i < points.Count; i++)
                path.LineTo(X(i), Y(points[i].Mastery));

            canvas.StrokeColor = primary;
            canvas.StrokeSize = 2;
            canvas.DrawPath(path);

            for (var i = 0; i < points.Count; i++)
            {
                canvas.FillColor = points[i].WasCorrect ? success : danger;
                canvas.FillCircle(X(i), Y(points[i].Mastery), 3.5f);
            }
        }
    }
}
