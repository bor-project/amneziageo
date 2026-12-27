using System.Net;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

internal sealed record ApplicationFilterTarget(
    string Path,
    bool Directory,
    bool Name = false,
    TrafficFilter? Filter = null,
    IPNetwork? Network = null);
