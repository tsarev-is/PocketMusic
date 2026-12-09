using Android.Content;
using Android.Util;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.DesignSystem;

internal sealed class AndroidFontScale(Context context) : IFontScale
{
    public double Scale => context.Resources!.Configuration!.FontScale;
    public double ToDip(float sp)
    {
        var metrics = context.Resources!.DisplayMetrics!;
        return TypedValue.ApplyDimension(ComplexUnitType.Sp, sp, metrics) / metrics.Density;
    }
}
