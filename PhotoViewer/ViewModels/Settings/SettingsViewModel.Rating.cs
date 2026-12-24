using PhotoViewer.Core.Design;
using ReactiveUI;
using RatingDbWriteMode = PhotoViewer.Core.Settings.RatingDatabaseWriteMode;

namespace PhotoViewer.ViewModels.Settings;

public partial class SettingsViewModel
{
    //////////////
    /// 星级设置
    //////////////

    private bool _showRating = true;
    public bool ShowRating
    {
        get => _showRating;
        set => this.RaiseAndSetIfChanged(ref _showRating, value);
    }

    private bool _safeSetRating = true;
    public bool SafeSetRating
    {
        get => _safeSetRating;
        set => this.RaiseAndSetIfChanged(ref _safeSetRating, value);
    }

    private bool _enableRatingDatabase;
    /// <summary>是否启用本地永久星级库（SETTINGS-09）。</summary>
    public bool EnableRatingDatabase
    {
        get => _enableRatingDatabase;
        set => this.RaiseAndSetIfChanged(ref _enableRatingDatabase, value);
    }

    private RatingDbWriteMode _ratingDatabaseWriteMode = RatingDbWriteMode.FileAndDatabase;
    /// <summary>星级数据库开启时的写入方式；关闭数据库时字段保留。</summary>
    public RatingDbWriteMode RatingDatabaseWriteMode
    {
        get => _ratingDatabaseWriteMode;
        set => this.RaiseAndSetIfChanged(ref _ratingDatabaseWriteMode, value);
    }

    /// <summary>数据库写入方式的统一展示项（四端设置页共用同一选项文案与顺序）。</summary>
    public sealed record RatingDatabaseWriteModeOption(RatingDbWriteMode Value)
    {
        public string DisplayName => GetRatingDatabaseWriteModeDisplayName(Value);
    }

    /// <summary>数据库写入方式可选列表。</summary>
    public IReadOnlyList<RatingDatabaseWriteModeOption> RatingDatabaseWriteModes { get; } =
    [
        new(RatingDbWriteMode.FileAndDatabase),
        new(RatingDbWriteMode.DatabaseOnly),
    ];

    /// <summary>读取指定数据库写入方式的统一展示文案。</summary>
    public static string GetRatingDatabaseWriteModeDisplayName(RatingDbWriteMode mode) => mode switch
    {
        RatingDbWriteMode.DatabaseOnly => Strings.Settings.ExifRatingDatabaseWriteModeDatabaseOnly,
        _ => Strings.Settings.ExifRatingDatabaseWriteModeFileAndDatabase,
    };
}
