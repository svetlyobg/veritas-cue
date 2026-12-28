using OpenCvSharp;

namespace VeritasCue.Vision;

/// <summary>
/// Detects hard shot cuts between consecutive decoded frames. Each frame is reduced to a small thumbnail
/// split into a 4×4 grid; the score is the mean earth mover's distance between the per-cell B/G/R value
/// histograms (0..1). A cut must exceed a fixed threshold and also stand out from the preceding frames,
/// so fades, lighting changes and steady motion do not count.
/// </summary>
public sealed class ShotCutDetector
{
    public const double CutThreshold = 0.10;
    public const double MinRatioToRecent = 3.0;

    private const int GridSize = 4;
    private const int CellWidth = 16;
    private const int CellHeight = 9;
    private const int CellPixels = CellWidth * CellHeight;
    private const int Channels = 3;
    private const int RecentCount = 8;

    private readonly Queue<double> _recent = new();
    private byte[]? _previous;

    public double LastScore { get; private set; }

    /// <summary>Returns true when <paramref name="bgrFrame"/> is the first frame of a new shot.</summary>
    public bool IsCut(Mat bgrFrame)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);

        byte[] current = BuildSortedCells(bgrFrame);
        byte[]? previous = _previous;
        _previous = current;
        if (previous is null)
        {
            LastScore = 0.0;
            return false;
        }

        long sum = 0;
        for (int i = 0; i < current.Length; i++)
        {
            sum += Math.Abs(current[i] - previous[i]);
        }

        LastScore = sum / (255.0 * current.Length);
        double typical = _recent.Count > 0 ? _recent.Average() : 0.0;
        bool isCut = LastScore >= CutThreshold && LastScore >= typical * MinRatioToRecent;
        if (isCut)
        {
            _recent.Clear();
        }
        else
        {
            _recent.Enqueue(LastScore);
            if (_recent.Count > RecentCount)
            {
                _recent.Dequeue();
            }
        }

        return isCut;
    }

    /// <summary>
    /// True when no cut lies between the two times. A cut time is the first frame of the new shot.
    /// </summary>
    public static bool IsSameShot(IReadOnlyList<double>? cutTimes, double timeA, double timeB)
    {
        if (cutTimes is null)
        {
            return true;
        }

        double from = Math.Min(timeA, timeB);
        double to = Math.Max(timeA, timeB);
        int lo = 0;
        int hi = cutTimes.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (cutTimes[mid] <= from)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo == cutTimes.Count || cutTimes[lo] > to;
    }

    /// <summary>
    /// Sorted values per cell and channel: the mean absolute difference of two sorted lists equals the
    /// earth mover's distance between their histograms, without bin-boundary artefacts.
    /// </summary>
    private static byte[] BuildSortedCells(Mat frame)
    {
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(GridSize * CellWidth, GridSize * CellHeight), 0, 0, InterpolationFlags.Area);
        small.GetArray(out Vec3b[] pixels);

        var cells = new byte[GridSize * GridSize * Channels * CellPixels];
        int offset = 0;
        for (int cy = 0; cy < GridSize; cy++)
        {
            for (int cx = 0; cx < GridSize; cx++)
            {
                for (int y = 0; y < CellHeight; y++)
                {
                    for (int x = 0; x < CellWidth; x++)
                    {
                        Vec3b p = pixels[((((cy * CellHeight) + y) * GridSize * CellWidth) + (cx * CellWidth)) + x];
                        int i = offset + (y * CellWidth) + x;
                        cells[i] = p.Item0;
                        cells[i + CellPixels] = p.Item1;
                        cells[i + (2 * CellPixels)] = p.Item2;
                    }
                }

                for (int c = 0; c < Channels; c++)
                {
                    Array.Sort(cells, offset, CellPixels);
                    offset += CellPixels;
                }
            }
        }

        return cells;
    }
}
