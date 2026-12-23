namespace Testigo.Core;

/// <summary>Prepara los puntos del gráfico para una pantalla con muchos menos píxeles que datos.</summary>
public static class ChartShape
{
    /// <summary>
    /// Separa en tramos sin cortes y resume cada uno. En ese orden: si se resumiera antes, los
    /// puntos quedarían tan separados que una línea continua parecería llena de huecos.
    /// </summary>
    public static List<List<HistoryPoint>> Segments(IReadOnlyList<HistoryPoint> points, TimeSpan gapLimit, TimeSpan span, int maxPoints)
    {
        var segments = new List<List<HistoryPoint>>();
        int start = 0;
        for (int i = 1; i <= points.Count; i++)
        {
            if (i < points.Count && points[i].Time - points[i - 1].Time <= gapLimit)
            {
                continue;
            }

            TimeSpan length = points[i - 1].Time - points[start].Time;
            segments.Add(Reduce(points, start, i, Math.Max(2, (int)Math.Ceiling(maxPoints * (length / span)))));
            start = i;
        }

        return segments;
    }

    /// <summary>Se queda con el punto más alto de cada grupo: los picos no se pueden perder.</summary>
    private static List<HistoryPoint> Reduce(IReadOnlyList<HistoryPoint> points, int start, int end, int max)
    {
        int count = end - start;
        var result = new List<HistoryPoint>(Math.Min(count, max));
        int groups = Math.Min(count, max);
        for (int g = 0; g < groups; g++)
        {
            int from = start + (int)((long)g * count / groups);
            int to = start + (int)((long)(g + 1) * count / groups);
            HistoryPoint top = points[from];
            for (int j = from + 1; j < to; j++)
            {
                if (points[j].Value > top.Value)
                {
                    top = points[j];
                }
            }

            result.Add(top);
        }

        return result;
    }
}
