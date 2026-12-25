using System.Drawing;
using System.Drawing.Drawing2D;

namespace Easel;

// 每帧的纯色描边复用线程内的 GDI+ 画笔：按颜色、线宽、连接、端帽与虚线样式缓存，调用方不得修改返回的画笔。
// 缓存项不归调用方所有；超过上限时退回一次性画笔，由调用方释放。
internal static class NativePenPool
{
    private const int MaxEntries = 128;

    [ThreadStatic]
    private static Dictionary<(int Color, long WidthBits, LineJoin Join, LineCap StartCap, LineCap EndCap, DashStyle DashStyle), System.Drawing.Pen>? cache;

    internal static System.Drawing.Pen Get(Color color, float width, LineJoin join, out bool owns)
        => Get(color, width, join, LineCap.Flat, LineCap.Flat, DashStyle.Solid, out owns);

    internal static System.Drawing.Pen Get(
        Color color,
        float width,
        LineJoin join,
        LineCap startCap,
        LineCap endCap,
        out bool owns)
        => Get(color, width, join, startCap, endCap, DashStyle.Solid, out owns);

    internal static System.Drawing.Pen Get(
        Color color,
        float width,
        LineJoin join,
        LineCap startCap,
        LineCap endCap,
        DashStyle dashStyle,
        out bool owns)
    {
        owns = false;
        if (width <= 0f)
        {
            width = 1f;
        }

        var map = cache;
        if (map is null)
        {
            map = [];
            cache = map;
        }

        var key = (color.ToArgb(), BitConverter.DoubleToInt64Bits(width), join, startCap, endCap, dashStyle);
        if (map.TryGetValue(key, out var pen))
        {
            return pen;
        }

        pen = new System.Drawing.Pen(color, width)
        {
            LineJoin = join,
            StartCap = startCap,
            EndCap = endCap,
            DashStyle = dashStyle,
        };
        if (map.Count >= MaxEntries)
        {
            owns = true;
            return pen;
        }

        map[key] = pen;
        return pen;
    }
}
