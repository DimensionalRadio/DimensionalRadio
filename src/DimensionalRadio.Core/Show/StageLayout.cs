namespace DimensionalRadio.Core.Show;

/// <summary>
/// 演出套装的版式。Classic 是星轨那套左图右字，另外三种跟着特效套装走。
/// 舞台按这个值切整块布局，不是只调几个间距。
/// </summary>
public enum StageLayout
{
    Classic,
    Holo,
    Crime,
    Pop,
    Custom
}
