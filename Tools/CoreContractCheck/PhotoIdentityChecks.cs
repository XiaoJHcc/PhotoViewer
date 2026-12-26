using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 照片身份探针、真实夹具元数据与 L1–L4 确定性匹配契约。
/// 只读 <c>Fixtures/</c>，不修改素材；临时缓存由用例自身持有。
/// </summary>
internal static class PhotoIdentityChecks
{
    private const string RawAFixture = "Fixtures/raw/A7C01489.ARW";
    private const string RawBFixture = "Fixtures/raw/A7C01495.ARW";
    private const string JpegFixture = "Fixtures/jpeg/color-srgb.jpg";
    private const string HeifFixture = "Fixtures/heif/color-srgb.heic";

    private static readonly DateTime RawACapture =
        new(2026, 8, 3, 22, 42, 35, DateTimeKind.Unspecified);
    private static readonly DateTime RawBCapture =
        new(2026, 8, 3, 22, 42, 45, DateTimeKind.Unspecified);

    /// <summary>与其它契约用例一致的入口签名；夹具路径相对仓库根。</summary>
    public static Task RunAsync(Checks c, string root) => RunAsync(c);

    public static async Task RunAsync(Checks c)
    {
        var rawAReading = await ReadProbeAsync(c, "A7C01489", RawAFixture);
        var rawBReading = await ReadProbeAsync(c, "A7C01495", RawBFixture);
        var jpegReading = await ReadProbeAsync(c, "JPEG 色卡", JpegFixture);
        var heifReading = await ReadProbeAsync(c, "HEIF 色卡", HeifFixture);

        VerifyProbeFields(c, rawAReading, rawBReading, jpegReading, heifReading);
        await VerifySingleOpenAsync(c);
        VerifyUniqueMatches(c, rawAReading);
        VerifyFullSignatureMatches(c, rawAReading);
        VerifyRenamedMatches(c, rawAReading);
        VerifyUnidentifiable(c, rawAReading, jpegReading, heifReading);
        VerifyEnrich(c, rawAReading);
        VerifyMultiDotIdentity(c);
        await VerifyImageFileIdentityAsync(c, rawAReading);
    }

    private static async Task<PhotoIdentityProbeResult> ReadProbeAsync(
        Checks c, string label, string fixturePath)
    {
        var reading = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(fixturePath));
        if (reading is { } value) return value;

        c.Fail($"{label} 身份探针", "读取返回 null");
        return new PhotoIdentityProbeResult(
            null, new PhotoIdentityProbe(originalStem: PhotoIdentityProbe.StemFromFileName(fixturePath)), default);
    }

    private static void VerifyProbeFields(
        Checks c,
        PhotoIdentityProbeResult rawA,
        PhotoIdentityProbeResult rawB,
        PhotoIdentityProbeResult jpeg,
        PhotoIdentityProbeResult heif)
    {
        c.Section("身份探针：真实素材字段与规范化");
        c.Equal("ARW 拍摄墙钟取 EXIF DateTimeOriginal", (DateTime?)RawACapture, rawA.CaptureWallTime);
        c.Equal("ARW 探针墙钟与结果一致", rawA.CaptureWallTime, rawA.Identity.CaptureWallTime);
        c.Equal("ARW 亚秒规范化为 3 位毫秒", "019", rawA.Identity.CaptureSubSec);
        c.Equal("ARW 时区偏移 +08:00", "+08:00", rawA.Identity.CaptureTzOffset);
        c.Equal("ARW 厂商 trim + upper", "SONY", rawA.Identity.CameraMake);
        c.Equal("ARW 机型 trim + upper", "ILCE-7CM2", rawA.Identity.CameraModel);
        c.Equal("ARW 主文件名小写去扩展名", "a7c01489", rawA.Identity.OriginalStem);
        c.Equal("ARW 焦距整数化 ×100", (int?)3500, rawA.Identity.FocalLengthX100);
        c.Equal("ARW 光圈整数化 ×100", (int?)280, rawA.Identity.ApertureX100);
        c.Equal("ARW 快门微秒", (long?)2500, rawA.Identity.ExposureUs);
        c.Equal("ARW ISO", (int?)3200, rawA.Identity.Iso);
        c.True("ARW 具备可关联身份", rawA.Identity.HasValidCaptureIdentity);
        c.True("ARW 有 EXIF 时间才计算 v2 指纹",
            rawA.Identity.LegacyFingerprint is { Length: 40 } fingerprint &&
            fingerprint.All(char.IsAsciiHexDigitLower));
        c.True("两张 ARW 的拍摄时间不同", rawA.CaptureWallTime != rawB.CaptureWallTime);
        c.Equal("第二张 ARW 亚秒", "579", rawB.Identity.CaptureSubSec);

        c.True("JPEG 无 EXIF 拍摄时间", jpeg.CaptureWallTime is null);
        c.True("JPEG 探针不以外界修改时间顶替墙钟", jpeg.Identity.CaptureWallTime is null);
        c.True("JPEG 无可关联身份", !jpeg.Identity.HasValidCaptureIdentity);
        c.True("JPEG 无 EXIF 时间不计算指纹", jpeg.Identity.LegacyFingerprint is null);
        c.Equal("JPEG 内嵌评分仍由同一次读取得到", 3, jpeg.Embedded.NumericValue);

        c.True("HEIF 无 EXIF 拍摄时间", heif.CaptureWallTime is null);
        c.True("HEIF 无可关联身份", !heif.Identity.HasValidCaptureIdentity);
        c.Equal("HEIF 内嵌评分仍由同一次读取得到", 3, heif.Embedded.NumericValue);

        c.True("ARW 不携带机身序列号（夹具契约）", rawA.Identity.CameraSerial is null);
        c.True("ARW 不携带 ImageUniqueID（夹具契约）", rawA.Identity.ImageUniqueId is null);
    }

    private static async Task VerifySingleOpenAsync(Checks c)
    {
        c.Section("身份探针单次开流");
        var counting = new CountingFileRef(new LocalFileRef(RawAFixture));
        var reading = await ExifLoader.LoadIdentityProbeAsync(counting);

        c.True("身份探针读取成功", reading is not null);
        c.Equal("照片内容只打开一次", 1, counting.OpenCount);
        c.Equal("身份探针不额外查询基本属性", 0, counting.BasicPropertiesCalls);
        c.Equal("一次读取同时返回内嵌评分", 0, reading!.Value.Embedded.NumericValue);
    }

    private static void VerifyUniqueMatches(Checks c, PhotoIdentityProbeResult rawA)
    {
        c.Section("L1：强唯一键");
        const string umid = "00112233445566778899aabbccddeeff";

        var umidStored = new PhotoIdentityProbe(ptpUmid: umid.ToLowerInvariant(), originalStem: "dsc0001");
        var umidIncoming = new PhotoIdentityProbe(ptpUmid: umid.ToUpperInvariant(), originalStem: "renamed");
        var umidMatch = PhotoIdentityMatcher.Match(
            umidIncoming, [new PhotoIdentityCandidate("asset-umid", umidStored)]);
        c.Equal("UMID 单独命中（大小写归一）", PhotoIdentityMatchKind.ExactUnique, umidMatch.Kind);
        c.Equal("UMID 命中返回对应资产", "asset-umid", umidMatch.Candidate?.AssetId);

        var uniqueStored = new PhotoIdentityProbe(
            cameraSerial: "S01-1234567", imageUniqueId: "abcdef0123456789");
        var uniqueIncoming = new PhotoIdentityProbe(
            cameraSerial: " S01-1234567 ", imageUniqueId: "ABCDEF0123456789");
        c.Equal("序列号 + ImageUniqueID 命中",
            PhotoIdentityMatchKind.ExactUnique,
            PhotoIdentityMatcher.Match(
                uniqueIncoming, [new PhotoIdentityCandidate("asset-unique", uniqueStored)]).Kind);

        var shutterStored = new PhotoIdentityProbe(cameraSerial: "S01-1234567", shutterCount: 8421);
        var shutterIncoming = new PhotoIdentityProbe(cameraSerial: "S01-1234567", shutterCount: 8421);
        c.Equal("序列号 + 快门计数命中",
            PhotoIdentityMatchKind.ExactUnique,
            PhotoIdentityMatcher.Match(
                shutterIncoming, [new PhotoIdentityCandidate("asset-shutter", shutterStored)]).Kind);

        c.True("仅有序列号不构成 L1 强键",
            !new PhotoIdentityProbe(cameraSerial: "S01-1234567").HasStrongUniqueKey);
        c.True("全零 UMID 是占位值而非强键",
            !new PhotoIdentityProbe(ptpUmid: "0000-0000-0000").HasStrongUniqueKey);
        c.True("序列号 + 全零 ImageUniqueID 不构成 L1",
            !new PhotoIdentityProbe(
                cameraSerial: "S01-1234567", imageUniqueId: "0000000000000000").HasStrongUniqueKey);
        c.True("序列号 + 零快门计数不构成 L1",
            !new PhotoIdentityProbe(cameraSerial: "S01-1234567", shutterCount: 0).HasStrongUniqueKey);
        c.Equal("占位唯一键拒绝参与跨文件 L1 匹配",
            PhotoIdentityMatchKind.Unidentifiable,
            PhotoIdentityMatcher.Match(
                new PhotoIdentityProbe(
                    cameraSerial: "S01-1234567", imageUniqueId: "0000000000000000"),
                [new PhotoIdentityCandidate("asset-zero", uniqueStored)]).Kind);
        c.Equal("带墙钟时占位 ImageUniqueID 也不会走 L1",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(
                new PhotoIdentityProbe(
                    captureWallTime: RawACapture,
                    originalStem: "different",
                    cameraSerial: "S01-1234567",
                    imageUniqueId: "0000000000000000"),
                [new PhotoIdentityCandidate("asset-zero", uniqueStored)]).Kind);

        var ambiguous = PhotoIdentityMatcher.Match(
            umidIncoming,
            [
                new PhotoIdentityCandidate("asset-a", umidStored),
                new PhotoIdentityCandidate("asset-b", umidStored),
            ]);
        c.Equal("UMID 多命中返回歧义", PhotoIdentityMatchKind.Ambiguous, ambiguous.Kind);
        c.True("歧义不携带候选", ambiguous.Candidate is null);

        var noWallClock = new PhotoIdentityProbe(ptpUmid: umid);
        c.True("缺墙钟但有强键仍可关联", noWallClock.HasValidCaptureIdentity);
        c.Equal("缺墙钟但 UMID 命中",
            PhotoIdentityMatchKind.ExactUnique,
            PhotoIdentityMatcher.Match(
                noWallClock, [new PhotoIdentityCandidate("asset-umid", umidStored)]).Kind);

        c.True("真实 ARW 无 L1 强键", !rawA.Identity.HasStrongUniqueKey);
    }

    private static void VerifyFullSignatureMatches(Checks c, PhotoIdentityProbeResult rawA)
    {
        c.Section("L2：同墙钟 + 同名/别名");
        var rawCandidate = new PhotoIdentityCandidate("asset-raw-a", rawA.Identity);

        var ptpWithoutSubSec = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: rawA.Identity.OriginalStem,
            cameraMake: rawA.Identity.CameraMake,
            cameraModel: rawA.Identity.CameraModel);
        var ptpMatch = PhotoIdentityMatcher.Match(ptpWithoutSubSec, [rawCandidate]);
        c.Equal("PTP 无 SubSec 与本地 RAW 同名匹配",
            PhotoIdentityMatchKind.FullSignature, ptpMatch.Kind);
        c.Equal("L2 命中返回 RAW 资产", "asset-raw-a", ptpMatch.Candidate?.AssetId);

        var aliasIncoming = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: "westlake-001",
            cameraModel: rawA.Identity.CameraModel);
        var aliasedCandidate = rawCandidate with { NameAliases = ["WestLake-001"] };
        c.Equal("别名主文件名参与 L2",
            PhotoIdentityMatchKind.FullSignature,
            PhotoIdentityMatcher.Match(aliasIncoming, [aliasedCandidate]).Kind);

        var modelMismatch = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: rawA.Identity.OriginalStem,
            cameraModel: "OTHER-CAMERA");
        c.Equal("双方机型不一致拒绝 L2",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(modelMismatch, [rawCandidate]).Kind);

        var subSecMismatch = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            captureSubSec: "020",
            originalStem: rawA.Identity.OriginalStem,
            cameraModel: rawA.Identity.CameraModel);
        c.Equal("双方亚秒都有值且不一致拒绝",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(subSecMismatch, [rawCandidate]).Kind);

        var serialOther = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            captureSubSec: rawA.Identity.CaptureSubSec,
            originalStem: rawA.Identity.OriginalStem,
            cameraModel: rawA.Identity.CameraModel,
            cameraSerial: "SERIAL-B");
        var serialCandidate = new PhotoIdentityCandidate(
            "asset-serial", rawA.Identity with { CameraSerial = "SERIAL-A" });
        c.Equal("双方序列号都有值且不一致拒绝",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(serialOther, [serialCandidate]).Kind);

        var sameSecondWithoutSubSec = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: rawA.Identity.OriginalStem,
            cameraModel: rawA.Identity.CameraModel);
        var ambiguous = PhotoIdentityMatcher.Match(
            sameSecondWithoutSubSec,
            [
                new PhotoIdentityCandidate("asset-1", sameSecondWithoutSubSec),
                new PhotoIdentityCandidate("asset-2", sameSecondWithoutSubSec),
            ]);
        c.Equal("同秒无 SubSec 多候选返回歧义", PhotoIdentityMatchKind.Ambiguous, ambiguous.Kind);
    }

    private static void VerifyRenamedMatches(Checks c, PhotoIdentityProbeResult rawA)
    {
        c.Section("L3：改名 + 亚秒与曝光签名");
        var rawCandidate = new PhotoIdentityCandidate("asset-raw-a", rawA.Identity);

        var renamed = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            captureSubSec: rawA.Identity.CaptureSubSec,
            originalStem: "westlake-001",
            cameraModel: rawA.Identity.CameraModel,
            focalLengthX100: rawA.Identity.FocalLengthX100,
            apertureX100: rawA.Identity.ApertureX100,
            exposureUs: rawA.Identity.ExposureUs,
            iso: rawA.Identity.Iso);
        var renamedMatch = PhotoIdentityMatcher.Match(renamed, [rawCandidate]);
        c.Equal("改名后按完整曝光签名命中", PhotoIdentityMatchKind.RenamedExact, renamedMatch.Kind);
        c.Equal("L3 命中返回原资产", "asset-raw-a", renamedMatch.Candidate?.AssetId);

        var isoMismatch = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            captureSubSec: rawA.Identity.CaptureSubSec,
            originalStem: "westlake-001",
            cameraModel: rawA.Identity.CameraModel,
            focalLengthX100: rawA.Identity.FocalLengthX100,
            apertureX100: rawA.Identity.ApertureX100,
            exposureUs: rawA.Identity.ExposureUs,
            iso: 100);
        c.Equal("曝光签名不一致拒绝 L3",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(isoMismatch, [rawCandidate]).Kind);

        var noSubSec = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: "westlake-001",
            cameraModel: rawA.Identity.CameraModel,
            focalLengthX100: rawA.Identity.FocalLengthX100,
            apertureX100: rawA.Identity.ApertureX100,
            exposureUs: rawA.Identity.ExposureUs,
            iso: rawA.Identity.Iso);
        c.Equal("缺亚秒不允许改名匹配",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(noSubSec, [rawCandidate]).Kind);

        var serialCandidate = new PhotoIdentityCandidate(
            "asset-serial", rawA.Identity with { CameraSerial = "SERIAL-A" });
        var serialIncoming = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            captureSubSec: rawA.Identity.CaptureSubSec,
            originalStem: "westlake-001",
            cameraModel: rawA.Identity.CameraModel,
            cameraSerial: "SERIAL-B",
            focalLengthX100: rawA.Identity.FocalLengthX100,
            apertureX100: rawA.Identity.ApertureX100,
            exposureUs: rawA.Identity.ExposureUs,
            iso: rawA.Identity.Iso);
        c.Equal("L3 双方序列号都有值且不一致拒绝",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(serialIncoming, [serialCandidate]).Kind);

        var ambiguousRenamed = PhotoIdentityMatcher.Match(
            renamed,
            [
                new PhotoIdentityCandidate("asset-1", renamed),
                new PhotoIdentityCandidate("asset-2", renamed),
            ]);
        c.Equal("同名曝光签名多候选返回歧义", PhotoIdentityMatchKind.Ambiguous, ambiguousRenamed.Kind);
    }

    private static void VerifyUnidentifiable(
        Checks c,
        PhotoIdentityProbeResult rawA,
        PhotoIdentityProbeResult jpeg,
        PhotoIdentityProbeResult heif)
    {
        c.Section("L4：无拍摄时间拒绝跨文件关联");
        var rawCandidate = new PhotoIdentityCandidate("asset-raw-a", rawA.Identity);

        c.Equal("真实 JPEG 无拍摄时间返回不可识别",
            PhotoIdentityMatchKind.Unidentifiable,
            PhotoIdentityMatcher.Match(jpeg.Identity, [rawCandidate]).Kind);
        c.Equal("真实 HEIF 无拍摄时间返回不可识别",
            PhotoIdentityMatchKind.Unidentifiable,
            PhotoIdentityMatcher.Match(heif.Identity, [rawCandidate]).Kind);
        c.Equal("空探针返回不可识别",
            PhotoIdentityMatchKind.Unidentifiable,
            PhotoIdentityMatcher.Match(new PhotoIdentityProbe(), [rawCandidate]).Kind);

        var sameSecondRenamed = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: "different-name",
            cameraModel: rawA.Identity.CameraModel);
        c.Equal("身份有效但无候选命中返回无匹配",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(sameSecondRenamed, [rawCandidate]).Kind);
    }

    private static void VerifyEnrich(Checks c, PhotoIdentityProbeResult rawA)
    {
        c.Section("Enrich：只补空列");
        var stored = new PhotoIdentityProbe(
            ptpUmid: "00112233445566778899aabbccddeeff",
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: "dsc0001",
            cameraMake: "KEEP-MAKE",
            cameraModel: "KEEP-MODEL",
            captureSubSec: "777");
        var enriched = PhotoIdentityProbe.Enrich(stored, rawA.Identity);

        c.Equal("已有非空厂商不被覆盖", "KEEP-MAKE", enriched.CameraMake);
        c.Equal("已有非空机型不被覆盖", "KEEP-MODEL", enriched.CameraModel);
        c.Equal("已有非空亚秒不被覆盖", "777", enriched.CaptureSubSec);
        c.Equal("UMID 保留", stored.PtpUmid, enriched.PtpUmid);
        c.Equal("空时区由新探针补齐", "+08:00", enriched.CaptureTzOffset);
        c.Equal("空焦距由新探针补齐", (int?)3500, enriched.FocalLengthX100);
        c.Equal("空光圈由新探针补齐", (int?)280, enriched.ApertureX100);
        c.Equal("空快门由新探针补齐", (long?)2500, enriched.ExposureUs);
        c.Equal("空 ISO 由新探针补齐", (int?)3200, enriched.Iso);

        var unchanged = PhotoIdentityProbe.Enrich(rawA.Identity, stored);
        c.Equal("反向 Enrich 不覆盖 RAW 真值", rawA.Identity.CaptureSubSec, unchanged.CaptureSubSec);
        c.Equal("反向 Enrich 补齐缺失 UMID", stored.PtpUmid, unchanged.PtpUmid);

        // PTP 无亚秒建档后由本地 RAW 补齐亚秒，LegacyFingerprint 须同步更新为完整 v2 哈希。
        var ptpNoSubSec = new PhotoIdentityProbe(
            captureWallTime: rawA.Identity.CaptureWallTime,
            originalStem: rawA.Identity.OriginalStem,
            cameraMake: rawA.Identity.CameraMake,
            cameraModel: rawA.Identity.CameraModel);
        var ptpEnriched = PhotoIdentityProbe.Enrich(ptpNoSubSec, rawA.Identity);
        c.Equal("PTP 补齐亚秒", rawA.Identity.CaptureSubSec, ptpEnriched.CaptureSubSec);
        c.Equal("PTP 补齐亚秒后 LegacyFingerprint 与 RAW 完整 v2 指纹一致",
            rawA.Identity.LegacyFingerprint, ptpEnriched.LegacyFingerprint);
    }

    private static void VerifyMultiDotIdentity(Checks c)
    {
        c.Section("IDEN-01/05 多点文件名与主文件名幂等");
        c.Equal("多点文件名只剥离一次扩展名", "dsc.001", PhotoIdentityProbe.StemFromFileName("DSC.001.jpg"));
        c.Equal("多点文件名第二张保持独立", "dsc.002", PhotoIdentityProbe.StemFromFileName("DSC.002.jpg"));
        c.Equal("带目录路径的多点文件名", "dsc.001", PhotoIdentityProbe.StemFromFileName("C:/dir/DSC.001.ARW"));
        c.Equal("普通文件名去扩展名", "dsc01234", PhotoIdentityProbe.StemFromFileName("DSC01234.JPG"));
        c.Equal("无扩展名文件名原样小写", "photo", PhotoIdentityProbe.StemFromFileName("photo"));
        c.True("空白文件名返回 null", PhotoIdentityProbe.StemFromFileName("   ") is null);
        c.Equal("同次曝光 RAW+JPEG 多点主文件名一致",
            PhotoIdentityProbe.StemFromFileName("DSC.001.ARW"),
            PhotoIdentityProbe.StemFromFileName("DSC.001.JPG"));

        var wall = new DateTime(2026, 8, 4, 10, 20, 30, DateTimeKind.Unspecified);
        var probe = new PhotoIdentityProbe(
            captureWallTime: wall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.001.jpg"),
            cameraModel: "ILCE-7CM2");
        c.Equal("探针保留多点主文件名", "dsc.001", probe.OriginalStem);
        c.True("多点主文件名样本无强唯一键且无亚秒",
            !probe.HasStrongUniqueKey && probe.CaptureSubSec is null);

        PhotoIdentityProbe roundTrip = probe;
        for (int i = 0; i < 5; i++)
        {
            roundTrip = new PhotoIdentityProbe(
                captureWallTime: roundTrip.CaptureWallTime,
                originalStem: roundTrip.OriginalStem,
                cameraModel: roundTrip.CameraModel);
        }

        c.Equal("反复规范化往返幂等不剥离点号后缀", "dsc.001", roundTrip.OriginalStem);
        c.Equal("Enrich 保留多点主文件名", "dsc.001",
            PhotoIdentityProbe.Enrich(probe, new PhotoIdentityProbe(
                captureWallTime: wall,
                originalStem: PhotoIdentityProbe.StemFromFileName("DSC.001.jpg"),
                cameraModel: "ILCE-7CM2")).OriginalStem);

        var burstB = new PhotoIdentityProbe(
            captureWallTime: wall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.002.jpg"),
            cameraModel: "ILCE-7CM2");
        c.Equal("同秒无亚秒不同多点文件名不匹配",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(burstB, [new PhotoIdentityCandidate("asset-001", probe)]).Kind);

        var pairJpeg = new PhotoIdentityProbe(
            captureWallTime: wall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.001.JPG"),
            cameraModel: "ILCE-7CM2");
        var pairMatch = PhotoIdentityMatcher.Match(pairJpeg, [new PhotoIdentityCandidate("asset-001", probe)]);
        c.Equal("同名 RAW+JPEG 多点文件按 L2 完整签名命中",
            PhotoIdentityMatchKind.FullSignature, pairMatch.Kind);
        c.Equal("同名 RAW+JPEG 命中返回对应资产", "asset-001", pairMatch.Candidate?.AssetId);

        var subSecProbe = new PhotoIdentityProbe(
            captureWallTime: wall,
            captureSubSec: "123",
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.001.jpg"),
            cameraModel: "ILCE-7CM2");
        var subSecCandidate = new PhotoIdentityProbe(
            captureWallTime: wall,
            captureSubSec: "456",
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.001.jpg"),
            cameraModel: "ILCE-7CM2");
        c.Equal("同秒不同亚秒同多点名不匹配",
            PhotoIdentityMatchKind.NoMatch,
            PhotoIdentityMatcher.Match(subSecProbe, [new PhotoIdentityCandidate("asset-002", subSecCandidate)]).Kind);
    }

    private static async Task VerifyImageFileIdentityAsync(Checks c, PhotoIdentityProbeResult rawA)
    {
        c.Section("ImageFile 保存首读身份探针");
        var counting = new CountingFileRef(new LocalFileRef(RawAFixture));
        var image = new ImageFile(counting);
        var cache = new SessionMetadataCache();
        await image.LoadSortAndRatingAsync(CancellationToken.None, RatingSidecarIndex.Empty, cache);

        c.Equal("首读只打开照片一次", 1, counting.OpenCount);
        c.True("首读保存身份探针", image.Identity is not null);
        c.Equal("首读探针墙钟", (DateTime?)RawACapture, image.Identity?.CaptureWallTime);
        c.Equal("首读探针亚秒", rawA.Identity.CaptureSubSec, image.Identity?.CaptureSubSec);
        c.Equal("首读探针焦距", rawA.Identity.FocalLengthX100, image.Identity?.FocalLengthX100);

        var secondCounting = new CountingFileRef(new LocalFileRef(RawAFixture));
        var second = new ImageFile(secondCounting);
        await second.LoadSortAndRatingAsync(CancellationToken.None, RatingSidecarIndex.Empty, cache);

        c.Equal("会话缓存命中不再打开照片", 0, secondCounting.OpenCount);
        c.Equal("缓存恢复身份探针", rawA.Identity.CaptureSubSec, second.Identity?.CaptureSubSec);
        c.Equal("缓存恢复拍摄墙钟", (DateTime?)RawACapture, second.Identity?.CaptureWallTime);
    }

    /// <summary>统计文件内容开流与基本属性查询，验证单次读取与零 mtime 回退。</summary>
    private sealed class CountingFileRef(IFileRef inner) : IFileRef
    {
        private int _openCount;
        private int _basicPropertiesCalls;

        public int OpenCount => Volatile.Read(ref _openCount);
        public int BasicPropertiesCalls => Volatile.Read(ref _basicPropertiesCalls);

        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openCount);
            return inner.OpenReadAsync(cancellationToken);
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _basicPropertiesCalls);
            return inner.GetBasicPropertiesAsync(cancellationToken);
        }

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }
}
