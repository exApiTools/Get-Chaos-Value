using System.Collections.Generic;

namespace Ninja_Price.API.PoeNinja;

public class Corpses
{
    public class RootObject
    {
        public List<Line> Lines { get; set; }
    }

    public class Line
    {
        public string Name { get; set; }
        public Sparkline Sparkline { get; set; }
        public double? ChaosValue { get; set; }
        public string DetailsId { get; set; }
    }

    public class Sparkline
    {
        public List<double?> Data { get; set; }
        public double? TotalChange { get; set; }
    }
}