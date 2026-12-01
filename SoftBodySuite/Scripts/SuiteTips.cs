using System.Collections.Generic;

namespace SoftBodySuite
{
    // The "?" texts of the main window, keyed by control name ("Slider_radius"), and for
    // section headings by "Sec_<title>" or "Sec_<title>/<sub-title>".
    public static partial class SuiteTips
    {
        static Dictionary<string, string> all;

        public static Dictionary<string, string> All()
        {
            if (all != null) return all;
            Dictionary<string, string> d = new Dictionary<string, string>();
            AddBasics(d);
            AddWobble(d);
            AddJelloSquish(d);
            AddClothes(d);
            AddField(d);
            all = d;
            return d;
        }
    }
}
