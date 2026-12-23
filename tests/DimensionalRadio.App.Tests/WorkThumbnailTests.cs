using System.IO;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Tests;

/// <summary>作品库缩略图改成按需解码后，坏文件和缺文件都不能把列表弄崩。</summary>
public class WorkThumbnailTests
{
    [Fact]
    public void 文件不存在时返回空()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"dr-missing-{Guid.NewGuid():N}.jpg");
        Assert.Null(LibraryViewModel.LoadWorkThumbnail(missing));
    }

    [Fact]
    public void 文件不是图片时返回空()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dr-bad-{Guid.NewGuid():N}.jpg");
        File.WriteAllText(path, "这不是图片");
        try
        {
            Assert.Null(LibraryViewModel.LoadWorkThumbnail(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
