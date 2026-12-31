using System;
using System.Collections.Generic;
using System.Globalization;

namespace DivaModManager
{
    public class NaturalSort : IComparer<string>
    {
        private static readonly CompareInfo Chinese = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;

        public int Compare(string x, string y)
        {
            // Compare digit runs without converting long PV numbers to integers.
            int result = Chinese.Compare(x, y, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);
            if (result != 0 || x == null || y == null)
                return result;

            // Keep equal numbers deterministic, e.g. 2 before 02.
            int length = x.Length.CompareTo(y.Length);
            return length != 0 ? length : String.CompareOrdinal(x, y);
        }
    }
}
