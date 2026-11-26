namespace PocketAdmin;

public sealed class CpuChartView : GraphicsView
{
    public static readonly BindableProperty ChartDataProperty = BindableProperty.Create(
        nameof(ChartData), typeof(CpuChartFrame), typeof(CpuChartView), propertyChanged: OnChartDataChanged);

    public CpuChartFrame? ChartData
    {
        get => (CpuChartFrame?)GetValue(ChartDataProperty);
        set => SetValue(ChartDataProperty, value);
    }

    public CpuChartView()
    {
        Drawable = new CpuPlot();
    }

    private static void OnChartDataChanged(BindableObject bindable, object oldValue, object newValue)
    {
        var chart = (CpuChartView)bindable;
        ((CpuPlot)chart.Drawable).Frame = (CpuChartFrame?)newValue;
        chart.Invalidate();
    }

    private sealed class CpuPlot : IDrawable
    {
        private static readonly Color GridColor = Color.FromArgb("#29374B");
        private static readonly Color LineColor = Color.FromArgb("#6EE7D2");

        public CpuChartFrame? Frame { get; set; }

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            var area = dirtyRect.Inflate(-3, -4);
            if (area.Width <= 0 || area.Height <= 0)
                return;

            canvas.StrokeColor = GridColor;
            canvas.StrokeSize = 1;
            for (int line = 0; line <= 4; line++)
            {
                float y = area.Top + area.Height * line / 4;
                canvas.DrawLine(area.Left, y, area.Right, y);
            }
            if (Frame is not { } frame)
                return;

            canvas.StrokeColor = LineColor;
            canvas.FillColor = LineColor;
            canvas.StrokeSize = 2;
            PointF? previous = null;
            double previousTime = 0;
            // Пропуски и паузы не заменяем вымышленными значениями загрузки.
            foreach (var sample in frame.Points)
            {
                if (sample.Percent is not double percent)
                {
                    previous = null;
                    continue;
                }

                float x = area.Right - area.Width * (float)Math.Clamp((frame.Time - sample.Time) / 60, 0, 1);
                float y = area.Bottom - area.Height * (float)(Math.Clamp(percent, 0, 100) / 100);
                if (previous is PointF point && sample.Time - previousTime <= 12)
                    canvas.DrawLine(point.X, point.Y, x, y);
                canvas.FillCircle(x, y, 2);
                previous = new PointF(x, y);
                previousTime = sample.Time;
            }
        }
    }
}
