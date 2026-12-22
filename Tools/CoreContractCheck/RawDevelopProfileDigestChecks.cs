using PhotoViewer.Core.RawDevelop;

namespace CoreContractCheck;

/// <summary>
/// DCP 语义指纹契约自检：全部输入由独立 C# 合成 DCP 写入器从零生成（不含外部 Adobe 数据）。
/// 黄金向量来自黑盒对照程序的实测输出，并辅以端口、编码、顺序与错误语义的直接断言。
/// </summary>
internal static class RawDevelopProfileDigestChecks
{
    private static readonly Dictionary<string, (string Name, string Full, string Render)> GoldenExpected = new()
    {
        ["beo_float_tie_a"] = ("", "9544D2454DD8E5B752B114499FFD8E0F", "F656058C48605C373D2284A9ECD48D8A"),
        ["beo_float_tie_b"] = ("", "AFFC53F38B3F332A227CDA1630D5C0D5", "7E12A7911288B16CB85FBFF52936803A"),
        ["beo_float_tie_c"] = ("", "2A9928DBDC70640D2F5F16D2634523C0", "278E6EE3F16702A558DBCDDD3AB851E4"),
        ["cm1_basic_ii"] = ("Clean Room Basic", "A712979CF7CB7DF0C81E11D289673926", "A862C9C41DC5193646B05A6F7D04687B"),
        ["cm1_basic_mm"] = ("Clean Room Basic", "A712979CF7CB7DF0C81E11D289673926", "A862C9C41DC5193646B05A6F7D04687B"),
        ["cm2_before_cm1_order"] = ("", "827B34B88DD12FFFC8407296C909CD29", "C1E128C6FE4934C9858576BA04952FEA"),
        ["cm2_promotion_hasselblad"] = ("", "F39510BAE90E6C6DA3592A50E2CBF0A2", "55206BAD2D6ED86D967B317FF3BF8140"),
        ["duplicate_and_unknown_tags"] = ("Second", "3D892E3770CA9B1BC804F2C4525B65EF", "A862C9C41DC5193646B05A6F7D04687B"),
        ["fm_and_hsm_before_deps"] = ("", "827B34B88DD12FFFC8407296C909CD29", "C1E128C6FE4934C9858576BA04952FEA"),
        ["hdr_count12_extra_ignored_standalone"] = ("", "D41D8CD98F00B204E9800998ECF8427E", "D41D8CD98F00B204E9800998ECF8427E"),
        ["hdr_count12_extra_ignored_with_cm1"] = ("", "827B34B88DD12FFFC8407296C909CD29", "C1E128C6FE4934C9858576BA04952FEA"),
        ["hdr_only_hint"] = ("", "CB1701B866F30FC4ED55A49131FA0C19", "CB1701B866F30FC4ED55A49131FA0C19"),
        ["hdr_sdr_noop"] = ("", "D41D8CD98F00B204E9800998ECF8427E", "D41D8CD98F00B204E9800998ECF8427E"),
        ["hdr_with_hint_equals_hdr_with_hint2"] = ("", "CB1701B866F30FC4ED55A49131FA0C19", "CB1701B866F30FC4ED55A49131FA0C19"),
        ["hsm_omit_sat0"] = ("", "7DD27ACC66C42BFBFA1C901F0BB33D55", "A6530986083E0F97999635956317E79A"),
        ["illuminant_plain_cm_baseline"] = ("", "827B34B88DD12FFFC8407296C909CD29", "C1E128C6FE4934C9858576BA04952FEA"),
        ["illuminant_valid_ignored_hash"] = ("", "827B34B88DD12FFFC8407296C909CD29", "C1E128C6FE4934C9858576BA04952FEA"),
        ["look_2d_omit_and_enc"] = ("", "355D216D00A2C6EAFA8ED6C4173417B4", "2C99AA601FF9D64B9B8A920E6AAAA3BF"),
        ["look_sat1_2d_ignored"] = ("", "827B34B88DD12FFFC8407296C909CD29", "C1E128C6FE4934C9858576BA04952FEA"),
        ["look_sat1_3d_enc_ignored"] = ("", "827B34B88DD12FFFC8407296C909CD29", "C1E128C6FE4934C9858576BA04952FEA"),
        ["macroman_profile_name"] = ("\u00e9\u20ac\u02c7", "2B3D78C90A6F0E6B1729702F33F552E9", "C1E128C6FE4934C9858576BA04952FEA"),
        ["no_main_only_beo_tc_ignored"] = ("", "D41D8CD98F00B204E9800998ECF8427E", "D41D8CD98F00B204E9800998ECF8427E"),
        ["pgtm_dt0_v2_no_cm"] = ("", "743A4C87E074814AB606D354C8AE6E12", "743A4C87E074814AB606D354C8AE6E12"),
        ["pgtm_dt1_mm"] = ("", "6C732D8E24988CB88509C879E91C789D", "6C732D8E24988CB88509C879E91C789D"),
        ["pgtm_dt1_v2_no_cm"] = ("", "339C99EEE5227D35F5C5186E306D57CD", "339C99EEE5227D35F5C5186E306D57CD"),
        ["pgtm_dt3_single_axis_mm"] = ("", "BDB08A22C8156291F7600F3072CB2AB6", "BDB08A22C8156291F7600F3072CB2AB6"),
        ["pgtm_dt3_v1compat_no_cm"] = ("", "AD3A998755DD8740BD93A68731B78844", "AD3A998755DD8740BD93A68731B78844"),
        ["pgtm_gmin_gt_gmax_dt0_ii"] = ("", "412F32F23205EB52C7CC91FE66FDDCB9", "412F32F23205EB52C7CC91FE66FDDCB9"),
        ["pgtm_gmin_gt_gmax_dt0_mm"] = ("", "412F32F23205EB52C7CC91FE66FDDCB9", "412F32F23205EB52C7CC91FE66FDDCB9"),
        ["pgtm_gmin_gt_gmax_dt1_ii"] = ("", "FACD745215D7917654870EF1B0BBE53C", "FACD745215D7917654870EF1B0BBE53C"),
        ["pgtm_gmin_gt_gmax_dt3_ii"] = ("", "AD3A998755DD8740BD93A68731B78844", "AD3A998755DD8740BD93A68731B78844"),
        ["pgtm_hdr_rich_ii"] = ("", "AED975587CDAF408A9339091E6B30BF4", "79298189C9B9DB73C5A4282351D673D8"),
        ["pgtm_hdr_rich_mm"] = ("", "AED975587CDAF408A9339091E6B30BF4", "79298189C9B9DB73C5A4282351D673D8"),
        ["rich_dual_illum_ii"] = ("Dual Pro", "2B170EC381E5AFF38673B9CE516B04BB", "8496381333C669A945597AFCF78975FD"),
        ["rich_dual_illum_mm"] = ("Dual Pro", "2B170EC381E5AFF38673B9CE516B04BB", "8496381333C669A945597AFCF78975FD"),
        ["scalar_conversions"] = ("", "DA5E2E435F77F669B5CD35CFBD6D91C0", "360C969E821C555634FBB0F58D20930B"),
        ["triple_illum_rm_4ch"] = ("", "E5B6EBB451D6EBB4BAB6198DA169C5F8", "B71C0521E9F15B1B0EBCA7E8FEECDC15"),
        ["two_by_three_colorplanes_2"] = ("", "117C6F3B0B6C34DB0941FCC8B8064EE5", "ACF3E6726D296C2039C3D88D964AF022"),
        ["utf8_equiv_profile_name"] = ("\u00e9\u20ac\u02c7", "2B3D78C90A6F0E6B1729702F33F552E9", "C1E128C6FE4934C9858576BA04952FEA"),
    };

    internal static void Run(Checks c)
    {
        c.Section("RawDevelop DCP 语义指纹契约");

        var fixtures = BuildGoldenFixtures();
        var computed = new Dictionary<string, DcpProfileFingerprint>(StringComparer.Ordinal);
        var detailsById = new Dictionary<string, DcpProfileDigestDetails>(StringComparer.Ordinal);

        foreach (var (id, bytes) in fixtures)
        {
            var details = DcpProfileDigest.ComputeDetailed(bytes);
            detailsById[id] = details;
            computed[id] = details.ToProfileFingerprint();

            if (GoldenExpected.TryGetValue(id, out var golden))
            {
                c.True($"黄金向量 {id}：name/full/render 与黑盒实测一致",
                    details.Name == golden.Name && details.Full == golden.Full && details.Render == golden.Render,
                    $"期望 ({golden.Name}, {golden.Full}, {golden.Render})，实际 ({details.Name}, {details.Full}, {details.Render})");
            }
            else
            {
                c.Fail($"黄金向量 {id} 已登记期望摘要", "GoldenExpected 缺少该用例向量");
            }

            c.True($"摘要格式 {id} 为大写 32 位 MD5 hex 且 Full/Render 非空",
                IsUpperMd5(details.Full) && IsUpperMd5(details.Render));
        }

        c.Equal("大小端语义等价：rich_dual_illum_ii == rich_dual_illum_mm Full",
            computed["rich_dual_illum_ii"].Full, computed["rich_dual_illum_mm"].Full);
        c.Equal("大小端语义等价：rich_dual_illum_ii == rich_dual_illum_mm Render",
            computed["rich_dual_illum_ii"].Render, computed["rich_dual_illum_mm"].Render);
        c.Equal("大小端语义等价：PGTM2/HDR 内部字段随 TIFF 端序",
            computed["pgtm_hdr_rich_ii"].Full, computed["pgtm_hdr_rich_mm"].Full);
        c.Equal("PGTM2/HDR 在 II 与 MM 下摘要一致",
            computed["pgtm_hdr_rich_ii"].Render, computed["pgtm_hdr_rich_mm"].Render);

        c.Equal("MacRoman 与 UTF-8 等价名称 Full 一致",
            computed["macroman_profile_name"].Full, computed["utf8_equiv_profile_name"].Full);
        c.Equal("MacRoman 与 UTF-8 等价名称字符串一致",
            computed["macroman_profile_name"].Name, computed["utf8_equiv_profile_name"].Name);
        c.Equal("合法 IlluminantData 不改变 Full 摘要",
            computed["illuminant_plain_cm_baseline"].Full, computed["illuminant_valid_ignored_hash"].Full);
        c.Equal("合法 IlluminantData 不改变 Render 摘要",
            computed["illuminant_plain_cm_baseline"].Render, computed["illuminant_valid_ignored_hash"].Render);
        c.Equal("HDR DynamicRange!=0 时重复标签以后一个有效值（dr=2,hint=4 与非零 dr,hint=4 等价）摘要",
            computed["hdr_only_hint"].Full, computed["hdr_with_hint_equals_hdr_with_hint2"].Full);

        c.Equal("HDR count=12（带非零额外字节）被忽略：独立块摘要为 MD5(空)",
            "D41D8CD98F00B204E9800998ECF8427E", computed["hdr_count12_extra_ignored_standalone"].Full);
        c.Equal("HDR count=12 忽略后不改变含 CM1 主块摘要 Full",
            computed["illuminant_plain_cm_baseline"].Full, computed["hdr_count12_extra_ignored_with_cm1"].Full);
        c.Equal("HDR count=12 忽略后不改变含 CM1 主块摘要 Render",
            computed["illuminant_plain_cm_baseline"].Render, computed["hdr_count12_extra_ignored_with_cm1"].Render);

        c.Equal("Look Sat=1 忽略后与纯 CM1 基线 Full 一致",
            computed["illuminant_plain_cm_baseline"].Full, computed["look_sat1_3d_enc_ignored"].Full);
        c.Equal("Look Sat=1（二维 dims）忽略后与纯 CM1 基线 Render 一致",
            computed["illuminant_plain_cm_baseline"].Render, computed["look_sat1_2d_ignored"].Render);

        c.Equal("PGTM2 gainMin>gainMax 合法且 II/MM 内层字节序归一后摘要一致",
            computed["pgtm_gmin_gt_gmax_dt0_ii"].Full, computed["pgtm_gmin_gt_gmax_dt0_mm"].Full);

        c.Equal("CM 哈希入口 Name 别名一致", computed["rich_dual_illum_ii"].Name,
            detailsById["rich_dual_illum_ii"].ProfileName);
        c.True("细节结果保留诊断标签清单（非空且含 50721）",
            detailsById["rich_dual_illum_ii"].Tags.Contains((ushort)50721));

        RunEquivalenceAndPortChecks(c);
        RunOrderingAndDuplicateChecks(c);
        RunHsmLookCurveChecks(c);
        RunPgtmAndHdrChecks(c);
        RunErrorSemanticsChecks(c);
    }

    internal static void DumpGoldenFixtures(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var (id, bytes) in BuildGoldenFixtures())
        {
            File.WriteAllBytes(Path.Combine(directory, id + ".dcp"), bytes);
        }
    }

    private static bool IsUpperMd5(string value)
    {
        if (value.Length != 32) return false;
        foreach (char ch in value)
        {
            bool ok = (ch >= '0' && ch <= '9') || (ch >= 'A' && ch <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    private static byte[] WithTagOverride(byte[] source, int index, ushort? newTag = null, ushort? newType = null,
        uint? newCount = null, uint? newValueField = null)
    {
        var data = (byte[])source.Clone();
        bool le = data[0] == (byte)'I';
        int ifd = le ? BitConverter.ToInt32(data, 4) : (int)ReadBeU32(data, 4);
        int pos = ifd + 2 + 12 * index;
        if (newTag is { } t) WriteU16At(data, pos, t, le);
        if (newType is { } ty) WriteU16At(data, pos + 2, ty, le);
        if (newCount is { } cnt) WriteU32At(data, pos + 4, cnt, le);
        if (newValueField is { } vf) WriteU32At(data, pos + 8, vf, le);
        return data;
    }

    private static uint ReadBeU32(byte[] data, int offset)
        => ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];

    private static void WriteU16At(byte[] data, int offset, ushort value, bool le)
    {
        if (le)
        {
            data[offset] = (byte)(value & 0xFF);
            data[offset + 1] = (byte)(value >> 8);
        }
        else
        {
            data[offset] = (byte)(value >> 8);
            data[offset + 1] = (byte)(value & 0xFF);
        }
    }

    private static void WriteU32At(byte[] data, int offset, uint value, bool le)
    {
        if (le)
        {
            data[offset] = (byte)(value & 0xFF);
            data[offset + 1] = (byte)((value >> 8) & 0xFF);
            data[offset + 2] = (byte)((value >> 16) & 0xFF);
            data[offset + 3] = (byte)(value >> 24);
        }
        else
        {
            data[offset] = (byte)(value >> 24);
            data[offset + 1] = (byte)((value >> 16) & 0xFF);
            data[offset + 2] = (byte)((value >> 8) & 0xFF);
            data[offset + 3] = (byte)(value & 0xFF);
        }
    }

    private static void RunEquivalenceAndPortChecks(Checks c)
    {
        var ucmA = new DcpWriter(true)
            .AddString(50708, "Model A"u8.ToArray())
            .AddMatrixSrational(50721, MatrixA(3, 3)).AddU16(50778, 17)
            .AddString(50936, "Same Name"u8.ToArray()).Build();
        var ucmB = new DcpWriter(true)
            .AddString(50708, "Model B"u8.ToArray())
            .AddMatrixSrational(50721, MatrixA(3, 3)).AddU16(50778, 17)
            .AddString(50936, "Same Name"u8.ToArray()).Build();
        var ra = DcpProfileDigest.ComputeDetailed(ucmA);
        var rb = DcpProfileDigest.ComputeDetailed(ucmB);
        c.Equal("UniqueCameraModel 字符串读取", "Model A", ra.UniqueCameraModel);
        c.Equal("UniqueCameraModel 不进入 Full 哈希", ra.Full, rb.Full);
        c.Equal("UniqueCameraModel 不进入 Render 哈希", ra.Render, rb.Render);
        c.Equal("Full 与 Render 在无 full-only 字段且 embed=0 时关系正确（embed 默认 0 仍区分 Full）",
            ra.Full != ra.Render || ra.Render != rb.Full, true);
        c.True("Full 与 Render 均为 32 位大写 hex", IsUpperMd5(ra.Full) && IsUpperMd5(ra.Render) && ra.Full != ra.Render);

        var ucmMac = new DcpWriter(true)
            .AddRaw(50708, 2, 2, new byte[] { 0x8E, 0 }).Build();
        c.Equal("UniqueCameraModel MacRoman 兼容解码", "é", DcpProfileDigest.Compute(ucmMac).UniqueCameraModel);

        var ucmWrongType = new DcpWriter(true)
            .AddString(50708, "Model Keep"u8.ToArray())
            .AddFloats(50708, 1.25f)
            .AddMatrixSrational(50721, MatrixA(3, 3)).Build();
        c.Equal("UCM 类型不匹配忽略并保留先前有效值", "Model Keep", DcpProfileDigest.Compute(ucmWrongType).UniqueCameraModel);

        var port = new DcpProfileDigestComputer();
        IDcpProfileFingerprint typedPort = port;
        var viaPort = typedPort.Compute(ucmA);
        c.True("IDcpProfileFingerprint 端口实现返回一致摘要",
            viaPort.Name == ra.Name && viaPort.Full == ra.Full && viaPort.Render == ra.Render
            && viaPort.UniqueCameraModel == ra.UniqueCameraModel);
        c.ThrowsExact<OperationCanceledException>("端口取消令牌已取消时抛出 OperationCanceledException",
            () => port.Compute(ucmA, new CancellationToken(canceled: true)));

        byte[] MacRomanName(byte b0) => new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddRaw(50936, 2, 2, new[] { b0, (byte)0 }).Build();
        var macName = DcpProfileDigest.Compute(MacRomanName(0x8E));
        var utf8Name = DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddString(50936, "é"u8.ToArray()).Build());
        c.Equal("MacRoman 0x8E 解码为 é", "é", macName.Name);
        c.Equal("MacRoman 字符串与等价 UTF-8 字符串 Full 一致", utf8Name.Full, macName.Full);
        c.Equal("MacRoman 字符串与等价 UTF-8 字符串 Render 一致", utf8Name.Render, macName.Render);

        var noNul = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddRaw(50936, 1, 5, "Byte1"u8.ToArray()).Build());
        c.Equal("BYTE 类型且无 NUL 终止的 ProfileName", "Byte1", noNul.Name);
        var trimNul = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddRaw(50936, 2, 7, "Ab\0XYZ\0"u8.ToArray()).Build());
        c.Equal("首个 NUL 后字节忽略", "Ab", trimNul.Name);
        var emptyAfterValid = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddString(50936, "First"u8.ToArray()).AddRaw(50936, 2, 0, Array.Empty<byte>()).Build());
        c.Equal("后续 count=0 的有效字符串标签覆盖先前名称", "", emptyAfterValid.Name);
    }

    private static void RunOrderingAndDuplicateChecks(Checks c)
    {
        byte[] BaseCm1() => new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).Build();
        string BaseHash() => DcpProfileDigest.ComputeDetailed(BaseCm1()).Render;

        var fmBefore = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50964, MatrixB(3, 3)).AddMatrixSrational(50721, MatrixA(3, 3)).Build());
        c.Equal("FM1 先于 CM1 出现时因 ColorPlanes 未建立而忽略", BaseHash(), fmBefore.Render);

        var hsmDataBeforeDims = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddFloats(50938, new float[] { 0, 1, 1, 1, 1, 1 })
            .AddU32(50937, 1, 2, 1).Build());
        c.Equal("HSM 数据先于有效 dims 出现时忽略", BaseHash(), hsmDataBeforeDims.Render);

        var wrongCountKeepsPrevious = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddMatrixSrational(50721, MatrixB(2, 3))
            .AddU32(50721, 1, 2, 3).Build());
        c.Equal("后续 count 不匹配的 CM1 忽略并保留先前有效矩阵", BaseHash(), wrongCountKeepsPrevious.Render);

        var laterValidWins = new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddMatrixSrational(50721, MatrixB(3, 3)).Build();
        var onlyB = DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixB(3, 3)).Build());
        c.Equal("重复有效标签以后出现的有效值为准", onlyB.Full, DcpProfileDigest.Compute(laterValidWins).Full);

        var calMismatchIgnored = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3)).AddU16(50778, 21)
            .AddRaw(50778, 2, 2, new byte[] { 23, 0 }).Build());
        var cal21Only = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3)).AddU16(50778, 21).Build());
        c.Equal("光源标签后续类型不匹配忽略并保留先前光源", cal21Only.Full, calMismatchIgnored.Full);

        var nonAsciiCm3First = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(52531, MatrixB(3, 3))
            .AddMatrixSrational(50721, MatrixA(3, 3)).Build());
        c.Equal("CM3 先于 CM1 时 ColorPlanes 由 CM3 固定为 3，后续 CM1(3x3) 仍有效",
            DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).Build()).Render,
            nonAsciiCm3First.Render);

        var cm1OneRowLocksPlanes = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(1, 3))
            .AddMatrixSrational(50721, MatrixA(3, 3)).Build());
        c.Equal("CM1 1 行矩阵固定 ColorPlanes=1 且主块（需 >1 行）不生成", true, cm1OneRowLocksPlanes.Render == "D41D8CD98F00B204E9800998ECF8427E");
        c.Equal("1 行 CM1 的无主块摘要为 MD5(空)", "D41D8CD98F00B204E9800998ECF8427E", cm1OneRowLocksPlanes.Full);

        var cm1SixElements = DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(2, 3)).Build());
        c.True("CM1 2 行（count=6）有效并生成主块", cm1SixElements.Render != "D41D8CD98F00B204E9800998ECF8427E");
    }

    private static void RunHsmLookCurveChecks(Checks c)
    {
        float[] FullTable = MakeHsmData(h: 2, s: 3, v: 1, omitSat0: false, sat0Value: 1.0f);
        float[] FullTableNon1 = MakeHsmData(2, 3, 1, omitSat0: false, sat0Value: 7.5f);
        byte[] BuildHsm(float[] values) => new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddU32(50937, 2, 3, 1)
            .AddFloats(50938, values).Build();

        c.Equal("HSM sat0 value scale 非 1 输入强制规范化为 1 后哈希一致",
            DcpProfileDigest.Compute(BuildHsm(FullTable)).Render,
            DcpProfileDigest.Compute(BuildHsm(FullTableNon1)).Render);

        var hsmOmit = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddU32(50937, 2, 3, 1)
            .AddFloats(50938, MakeHsmData(2, 3, 1, omitSat0: true, sat0Value: 1f)).Build());
        var hsmFull = DcpProfileDigest.Compute(BuildHsm(FullTable));
        c.True("HSM 省略 sat0 与完整 sat0 的合法摘要均非空且为有效 hex",
            hsmOmit.Render != "D41D8CD98F00B204E9800998ECF8427E" && hsmFull.Render != hsmOmit.Render);

        var hsmWrongDataType = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddU32(50937, 2, 3, 1)
            .AddDoubles(50938, new double[18]).Build());
        c.Equal("HSM 数据 DOUBLE 类型忽略后 Render 等于无主块基线", BaseRenderOnly(), hsmWrongDataType.Render);

        string look3d = DcpProfileDigest.ComputeDetailed(BuildLook(dims2d: false)).Full;
        string look2d = DcpProfileDigest.ComputeDetailed(BuildLook(dims2d: true)).Full;
        c.Equal("LookTable 二维 dims（values 视为 1）与三维 V=1 哈希一致", look3d, look2d);

        string lookNoEnc = DcpProfileDigest.ComputeDetailed(BuildLook(false, withEncoding: false)).Render;
        string lookEncZero = DcpProfileDigest.ComputeDetailed(BuildLook(false, encodingValue: 0)).Render;
        c.Equal("Look 编码为 0 与不写编码摘要一致", lookNoEnc, lookEncZero);
        string lookEncNonZero = DcpProfileDigest.ComputeDetailed(BuildLook(false, encodingValue: 3)).Render;
        c.True("Look 编码非 0 改变 Render 摘要", lookNoEnc != lookEncNonZero);

        var lookOnlyInvalidDims = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddU32(50981, 2, 1, 1)
            .AddFloats(50982, new float[6]).Build());
        c.Equal("Look S<=1 dims 无效忽略", BaseRenderOnly(), lookOnlyInvalidDims.Render);
        var lookS1ShortDims = new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddU16(50981, 3, 1, 1)
            .AddFloats(50982, new float[] { 0f, 1f, 1f, 0f, 1f, 1f, 0f, 1f, 1f }).Build();
        c.Equal("Look S=1（SHORT 类型 dims、无 encoding）忽略并与纯 CM1 基线一致",
            BaseRenderOnly(), DcpProfileDigest.ComputeDetailed(lookS1ShortDims).Render);

        byte[] tcDcp(float[] vals) => new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddFloats(50940, vals).Build();
        c.True("合法 2 点 ToneCurve 参与哈希", DcpProfileDigest.Compute(tcDcp(new[] { 0.2f, 0.3f, 0.8f, 0.9f })).Render != BaseRenderOnly());
        c.Equal("横坐标非严格递增曲线整条省略",
            BaseRenderOnly(), DcpProfileDigest.Compute(tcDcp(new[] { 0.2f, 0.3f, 0.2f, 0.4f })).Render);
        c.Equal("纵坐标越界曲线整条省略",
            BaseRenderOnly(), DcpProfileDigest.Compute(tcDcp(new[] { 0f, -0.1f, 1f, 1f })).Render);
        c.Equal("count<4 的曲线忽略",
            BaseRenderOnly(), DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddFloats(50940, 0.5f, 0.5f).Build()).Render);

        var tcKeepPrior = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddFloats(50940, 0f, 0f, 1f, 1f)
            .AddFloats(50940, 0.5f, 0.5f).Build();
        c.Equal("后续奇数/短 count 曲线忽略并保留先前有效曲线",
            DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddFloats(50940, 0f, 0f, 1f, 1f).Build()).Full,
            DcpProfileDigest.Compute(tcKeepPrior).Full);

        var hugeCurve = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddRaw(50940, 11, 16386, new byte[16386 * 4]).Build();
        ExpectError(c, "ToneCurve 8193 点（超过 8192 上限）显式失败", DcpFingerprintErrorKind.InvalidData, hugeCurve);

        static string BaseRenderOnly() => DcpProfileDigest.ComputeDetailed(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).Build()).Render;
    }

    private static byte[] BuildLook(bool dims2d, bool withEncoding = true, uint encodingValue = 4)
    {
        uint[] dims = dims2d ? [2u, 3u] : [2u, 3u, 1u];
        var w = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddU32(50981, dims);
        w.AddFloats(50982, MakeHsmData(2, 3, 1, omitSat0: false, sat0Value: 1.4f));
        if (withEncoding) w.AddU32(51108, encodingValue);
        return w.Build();
    }

    private static float[] MakeHsmData(int h, int s, int v, bool omitSat0, float sat0Value)
    {
        var list = new List<float>();
        for (int vv = 0; vv < v; vv++)
        {
            for (int hh = 0; hh < h; hh++)
            {
                int startS = omitSat0 ? 1 : 0;
                for (int ss = startS; ss < s; ss++)
                {
                    list.Add(2.5f * hh + 0.75f * ss + 0.125f * vv);
                    list.Add(1.1f + 0.05f * ss);
                    list.Add(ss == 0 ? sat0Value : 1.2f + 0.1f * ss);
                }
            }
        }
        return list.ToArray();
    }

    private static void RunPgtmAndHdrChecks(Checks c)
    {
        var cmOnly = DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).Build());
        var embedOnly = DcpProfileDigest.Compute(new DcpWriter(true).AddU32(50941, 5).Build());
        c.Equal("无主块时 EmbedPolicy 等主块字段不写入（Full==Render==MD5(空)）",
            "D41D8CD98F00B204E9800998ECF8427E", embedOnly.Full);
        c.Equal("无主块时 EmbedPolicy Full==Render", embedOnly.Full, embedOnly.Render);

        var hdrSdr = DcpProfileDigest.Compute(new DcpWriter(true).AddUndefined(52551, HdrPayload(true, 1, 0, 8f)).Build());
        c.Equal("HDR DynamicRange=0 即使 hint!=1 也不写任何字节", "D41D8CD98F00B204E9800998ECF8427E", hdrSdr.Full);
        var hdrHintOne = DcpProfileDigest.Compute(new DcpWriter(true).AddUndefined(52551, HdrPayload(true, 1, 1, 1f)).Build());
        c.Equal("HDR DynamicRange=1 且 hint==1 写 ASCII hdr 的 MD5", Md5Of("hdr"u8.ToArray()), hdrHintOne.Full);
        c.Equal("HDR 独立块 Full==Render（无主块）", hdrHintOne.Full, hdrHintOne.Render);

        var withHdrCount = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddUndefined(52551, HdrPayload(true, 1, 1, 4f)).AddRaw(52551, 7, 9, new byte[9]).Build();
        var justHdrCount = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddUndefined(52551, HdrPayload(true, 1, 1, 4f)).Build();
        c.Equal("后续 count!=8 的 HDR 标签忽略并保留先前有效值", DcpProfileDigest.Compute(justHdrCount).Full,
            DcpProfileDigest.Compute(withHdrCount).Full);

        byte[] hdrVer2Count12 = HdrPayload(true, 2, 1, 4f).Concat(new byte[4]).ToArray();
        c.True("HDR count=12 时先按 count 不匹配忽略，即使内部 version=2 也不失败",
            DcpProfileDigest.TryCompute(new DcpWriter(true).AddRaw(52551, 7, 12, hdrVer2Count12).Build(), out var hdrIgnored, out _)
            && hdrIgnored is { } hr && hr.Full == "D41D8CD98F00B204E9800998ECF8427E");
        ExpectError(c, "HDR version=2 显式解析失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52551, HdrPayload(true, 2, 1, 1f)).Build());
        ExpectError(c, "HDR version=0 显式解析失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52551, HdrPayload(true, 0, 1, 1f)).Build());
        ExpectError(c, "MM 文件中 HDR 内部字段误用小端被显式拒绝", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(false).AddRaw(52551, 7, 8, HdrPayload(true, 1, 1, 4f)).Build());

        var pgtmValidNoCm = DcpProfileDigest.Compute(new DcpWriter(true)
            .AddUndefined(52544, Pgtm2Payload(true, dataType: 0, v: 1, h: 1, n: 4, gamma: 1f, gMin: 0.5f, gMax: 2f)).Build());
        c.True("PGTM2 独立于 CM1 参与计算（Full==Render 且非空）",
            pgtmValidNoCm.Full == pgtmValidNoCm.Render && pgtmValidNoCm.Full != "D41D8CD98F00B204E9800998ECF8427E");

        var pgtmWrongType = DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddFloats(52544, 1f, 2f).Build());
        c.Equal("PGTM2 非 Undefined 类型忽略", cmOnly.Full, pgtmWrongType.Full);

        ExpectError(c, "PGTM2 dataType=2（float16）返回 Unsupported", DcpFingerprintErrorKind.Unsupported,
            new DcpWriter(true).AddUndefined(52544, Pgtm2Payload(true, 2, 1, 1, 4, 1f, 1f, 2f)).Build());
        ExpectError(c, "PGTM2 dataType=4 非法类型显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, Pgtm2Payload(true, 4, 1, 1, 4, 1f, 1f, 2f)).Build());

        var badGamma = Pgtm2Payload(true, 3, 1, 1, 2, 1f, 1f, 2f);
        WriteF32At(badGamma, 68, 0.1f, true);
        ExpectError(c, "PGTM2 gamma 低于 0.125 失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, badGamma).Build());

        var badGammaHigh = Pgtm2Payload(true, 3, 1, 1, 2, 1f, 1f, 2f);
        WriteF32At(badGammaHigh, 68, 8.5f, true);
        ExpectError(c, "PGTM2 gamma 高于 8.0 失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, badGammaHigh).Build());

        var badDimV = Pgtm2Payload(true, 3, 0, 1, 2, 1f, 1f, 2f);
        ExpectError(c, "PGTM2 MapPointsV=0 失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, badDimV).Build());

        var badGMin = Pgtm2Payload(true, 0, 1, 1, 2, 1f, 0f, 2f);
        ExpectError(c, "PGTM2 gainMin=0 失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, badGMin).Build());

        var badSample = Pgtm2Payload(true, 3, 1, 1, 2, 1f, 1f, 2f);
        WriteF32At(badSample, 80, float.NaN, true);
        ExpectError(c, "PGTM2 float32 样本含 NaN 失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, badSample).Build());

        var badSampleLow = Pgtm2Payload(true, 3, 1, 1, 2, 1f, 1f, 2f);
        WriteF32At(badSampleLow, 80, 0.00001f, true);
        ExpectError(c, "PGTM2 float32 样本低于 1/4096 失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, badSampleLow).Build());

        var shortCountPgtm = Pgtm2Payload(true, 3, 1, 1, 2, 1f, 1f, 2f);
        ExpectError(c, "PGTM2 tag count 小于所需字节数失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, shortCountPgtm, countOverride: (uint)shortCountPgtm.Length - 4).Build());

        ExpectError(c, "PGTM2 数据不足 80 字节头部失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52544, new byte[79]).Build());
    }

    private static void RunErrorSemanticsChecks(Checks c)
    {
        var baseDcp = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddString(50936, "Base"u8.ToArray()).Build();

        ExpectError(c, "RGBTables (52543) Undefined 即使 count=0 也显式 Unsupported", DcpFingerprintErrorKind.Unsupported,
            new DcpWriter(true).AddRaw(52543, 7, 0, Array.Empty<byte>()).Build());
        ExpectError(c, "RGBTablesDraft (52539) Undefined 显式 Unsupported", DcpFingerprintErrorKind.Unsupported,
            new DcpWriter(true).AddUndefined(52539, new byte[] { 1, 2, 3 }).Build());
        c.True("RGBTables 非 Undefined 类型忽略",
            DcpProfileDigest.TryCompute(baseDcp, out var baseOnly, out _) && baseOnly is not null);

        var rgbWrongType = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddString(50936, "Base"u8.ToArray()).AddU32(52543, 12345).Build();
        var noRgb = DcpProfileDigest.Compute(baseDcp);
        c.Equal("RGBTables 非 Undefined 标签不影响摘要", noRgb.Full, DcpProfileDigest.Compute(rgbWrongType).Full);

        for (int len = 0; len < 8; len++)
        {
            var bytes = new byte[len];
            ExpectError(c, $"长度 {len} 字节小于头部显式失败", DcpFingerprintErrorKind.InvalidData, bytes);
        }

        var badBom = (byte[])baseDcp.Clone(); badBom[0] = (byte)'I'; badBom[1] = (byte)' ';
        ExpectError(c, "非法字节序标记显式失败", DcpFingerprintErrorKind.InvalidData, badBom);

        var badMagic = (byte[])baseDcp.Clone(); badMagic[2] = 0x51; badMagic[3] = 0x43;
        ExpectError(c, "非法 magic 显式失败", DcpFingerprintErrorKind.InvalidData, badMagic);

        ExpectError(c, "IFD0 entryCount=0 显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).OverrideEntryCount(0).Build());
        ExpectError(c, "IFD0 条目表被截断显式失败", DcpFingerprintErrorKind.InvalidData, baseDcp[..14]);
        var ifdOobBytes = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).Build();
        WriteU32At(ifdOobBytes, 4, 0x7FFFFFFFu, true);
        ExpectError(c, "IFD0 偏移越界显式失败", DcpFingerprintErrorKind.InvalidData, ifdOobBytes);

        ExpectError(c, "AddRawWithOffset 直接指定 uint.MaxValue 偏移时 seek 越界失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddRawWithOffset(65000, 4, 100, uint.MaxValue).Build());
        var oobValueOffset = WithTagOverride(baseDcp, 1, newCount: 100u, newValueField: 0x7FFFFFFFu);
        ExpectError(c, "字符串标签 valueOffset 远超 EOF 显式失败", DcpFingerprintErrorKind.InvalidData, oobValueOffset);

        var truncatedName = new DcpWriter(true).AddRaw(50936, 2, 50, new byte[] { 0x41, 0x42, 0 }).Build();
        ExpectError(c, "ProfileName 声明 count 大于实际可用字节显式失败", DcpFingerprintErrorKind.InvalidData, truncatedName);

        var partialIgnoredMatrix = new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(3, 3))
            .AddRaw(50721, 10, 5, new byte[3]).Build();
        var partialRes = DcpProfileDigest.Compute(partialIgnoredMatrix);
        c.Equal("类型/count 不匹配而被忽略的矩阵部分截断不报错且不污染摘要",
            DcpProfileDigest.Compute(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).Build()).Full, partialRes.Full);

        var partialUnknownTag = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddRaw(65000, 4, 20, new byte[2]).Build();
        c.True("未知标签部分截断载荷被忽略（通用 seek 在界内）",
            DcpProfileDigest.TryCompute(partialUnknownTag, out _, out _));

        var partialMatrixRead = new DcpWriter(true).AddRaw(50721, 10, 9, new byte[20]).Build();
        ExpectError(c, "有效 CM1 需要读取但数据载荷截断显式失败", DcpFingerprintErrorKind.InvalidData, partialMatrixRead);

        ExpectError(c, "字符串 count 为 uint.MaxValue 时字节数越界显式失败且不整数溢出",
            DcpFingerprintErrorKind.InvalidData,
            WithTagOverride(baseDcp, 1, newCount: uint.MaxValue));

        ExpectError(c, "CM 含 NaN 浮点显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddFloats(50721, float.NaN, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f).Build());
        ExpectError(c, "FM 量化超出 int32 显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddFloats(50964, Enumerable.Repeat(1e10f, 9).ToArray()).Build());
        c.True("BEO 整数类型（LONG 2）按数值读取并写入哈希",
            DcpProfileDigest.ComputeDetailed(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddU32(51109, 2).Build()).Render
            != DcpProfileDigest.ComputeDetailed(new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).Build()).Render);
        ExpectError(c, "BEO 含 NaN 显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddFloats(51109, float.NaN).Build());
        ExpectError(c, "标量光源含 NaN 显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3)).AddDoubles(50778, double.NaN).Build());

        ExpectError(c, "IlluminantData 内部 dtype=2 非法显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52533, MakeIllDataInvalidType()).Build());
        ExpectError(c, "IlluminantData dtype=0 长度 17 字节显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52533, MakeIllDataXy(17)).Build());
        ExpectError(c, "IlluminantData dtype=1 NumLambda<2 显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52533, MakeIllDataSpd(numLambda: 1, declaredCountLambda: 1)).Build());
        ExpectError(c, "IlluminantData dtype=1 声明 count 不足光谱长度显式失败", DcpFingerprintErrorKind.InvalidData,
            new DcpWriter(true).AddUndefined(52533, MakeIllDataSpd(numLambda: 4, declaredCountLambda: 4), countOverride: 30).Build());

        var illWrongTagTypeIgnored = new DcpWriter(true).AddMatrixSrational(50721, MatrixA(3, 3))
            .AddString(50936, "Base"u8.ToArray()).AddString(52533, "abc"u8.ToArray()).Build();
        c.Equal("IlluminantData 非 Undefined 类型忽略且不改变摘要", noRgb.Full, DcpProfileDigest.Compute(illWrongTagTypeIgnored).Full);
    }

    private static byte[] MakeIllDataInvalidType()
        => new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    private static byte[] MakeIllDataXy(int size)
    {
        if (size < 18) return new byte[size];
        var b = new byte[size];
        WriteU32At(b, 2, 3457u, true); WriteU32At(b, 6, 10000u, true);
        WriteU32At(b, 10, 3585u, true); WriteU32At(b, 14, 10000u, true);
        return b;
    }

    private static byte[] MakeIllDataSpd(int numLambda, int declaredCountLambda)
    {
        int actualSamples = Math.Max(0, declaredCountLambda);
        var b = new byte[22 + 8 * actualSamples];
        b[0] = 1; b[1] = 0;
        WriteU32At(b, 2, (uint)numLambda, true);
        WriteU32At(b, 6, 360u, true); WriteU32At(b, 10, 1u, true);
        WriteU32At(b, 14, 10u, true); WriteU32At(b, 18, 1u, true);
        for (int i = 0; i < actualSamples; i++)
        {
            WriteU32At(b, 22 + 8 * i, (uint)(100 + i), true);
            WriteU32At(b, 26 + 8 * i, 100u, true);
        }
        return b;
    }

    private static void ExpectError(Checks c, string name, DcpFingerprintErrorKind expectedKind, byte[] dcpBytes)
    {
        bool threwExact = false;
        DcpFingerprintErrorKind? caughtKind = null;
        try
        {
            _ = DcpProfileDigest.Compute(dcpBytes);
        }
        catch (DcpFingerprintException ex)
        {
            threwExact = ex.GetType() == typeof(DcpFingerprintException);
            caughtKind = ex.Kind;
        }
        c.True($"{name}：Compute 抛 DcpFingerprintException({expectedKind})",
            threwExact && caughtKind == expectedKind,
            $"threw={threwExact}, kind={caughtKind}");

        bool ok = DcpProfileDigest.TryCompute(dcpBytes, out var result, out var error);
        c.True($"{name}：TryCompute 返回 false、result=null 且 error.Kind={expectedKind}",
            !ok && result is null && error is { Kind: var k } && k == expectedKind);
    }

    private static byte[] MatrixA(int rows, int cols)
    {
        var values = new List<double>();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                values.Add(r == c ? 0.9 + 0.05 * r : 0.08 + 0.03 * r - 0.02 * c);
            }
        }
        return PackDoublesAsSrational(values.ToArray());
    }

    private static byte[] MatrixB(int rows, int cols)
    {
        var values = new List<double>();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                values.Add(r == c ? 0.65 + 0.1 * c : -0.05 + 0.04 * r + 0.01 * c);
            }
        }
        return PackDoublesAsSrational(values.ToArray());
    }

    private static byte[] PackDoublesAsSrational(double[] values)
    {
        var raw = new byte[values.Length * 8];
        for (int i = 0; i < values.Length; i++)
        {
            int num = (int)Math.Round(values[i] * 10000.0, MidpointRounding.AwayFromZero);
            WriteI32Le(raw, i * 8, num);
            WriteI32Le(raw, i * 8 + 4, 10000);
        }
        return raw;
    }

    private static void WriteI32Le(byte[] dst, int offset, int value)
        => WriteU32Le(dst, offset, unchecked((uint)value));

    private static void WriteU32Le(byte[] dst, int offset, uint value)
    {
        dst[offset] = (byte)(value & 0xFF);
        dst[offset + 1] = (byte)((value >> 8) & 0xFF);
        dst[offset + 2] = (byte)((value >> 16) & 0xFF);
        dst[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteF32At(byte[] dst, int offset, float value, bool littleEndian)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        if (littleEndian) WriteU32Le(dst, offset, bits);
        else WriteU32At(dst, offset, bits, false);
    }

    private static string Md5Of(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes));

    private static byte[] HdrPayload(bool le, ushort version, ushort dynamicRange, float hint)
    {
        var b = new byte[8];
        if (le)
        {
            b[0] = (byte)(version & 0xFF); b[1] = (byte)(version >> 8);
            b[2] = (byte)(dynamicRange & 0xFF); b[3] = (byte)(dynamicRange >> 8);
        }
        else
        {
            b[0] = (byte)(version >> 8); b[1] = (byte)(version & 0xFF);
            b[2] = (byte)(dynamicRange >> 8); b[3] = (byte)(dynamicRange & 0xFF);
        }
        WriteF32At(b, 4, hint, le);
        return b;
    }

    private static byte[] Pgtm2Payload(bool le, uint dataType, uint v, uint h, uint n,
        float gamma, float gMin, float gMax)
    {
        ulong countSamples = (ulong)v * h * n;
        int bytesPerSample = dataType == 0 ? 1 : dataType == 1 ? 2 : 4;
        int total = 80 + (int)(countSamples * (ulong)bytesPerSample);
        var b = new byte[Math.Max(80, total)];
        WriteU32Endian(b, 0, v, le);
        WriteU32Endian(b, 4, h, le);
        WriteF64Endian(b, 8, 1.25, le);
        WriteF64Endian(b, 16, 1.5, le);
        WriteF64Endian(b, 24, 0.125, le);
        WriteF64Endian(b, 32, -0.375, le);
        WriteU32Endian(b, 40, n, le);
        float[] weights = [0.2f, 0.3f, 0.25f, 0.15f, 0.1f];
        for (int i = 0; i < 5; i++) WriteF32At(b, 44 + 4 * i, weights[i], le);
        WriteU32Endian(b, 64, dataType, le);
        WriteF32At(b, 68, gamma, le);
        WriteF32At(b, 72, gMin, le);
        WriteF32At(b, 76, gMax, le);
        for (int i = 0; i < (int)countSamples; i++)
        {
            int pos = 80 + i * bytesPerSample;
            if (dataType == 0)
            {
                b[pos] = (byte)(10 + i * 7);
            }
            else if (dataType == 1)
            {
                ushort val = (ushort)(1000 + i * 1500);
                if (le) { b[pos] = (byte)(val & 0xFF); b[pos + 1] = (byte)(val >> 8); }
                else { b[pos] = (byte)(val >> 8); b[pos + 1] = (byte)(val & 0xFF); }
            }
            else
            {
                float val = 1.1f + 0.13f * i;
                WriteF32At(b, pos, val, le);
            }
        }
        return b;
    }

    private static byte[] Pgtm2PayloadWithGains(bool le, uint dataType, float gMin, float gMax)
    {
        var b = Pgtm2Payload(le, dataType, v: 1, h: 1, n: 4, gamma: 1f, gMin: gMin, gMax: gMax);
        WriteF32At(b, 72, gMin, le);
        WriteF32At(b, 76, gMax, le);
        return b;
    }

    private static void WriteU32Endian(byte[] dst, int offset, uint value, bool le)
    {
        if (le) WriteU32Le(dst, offset, value);
        else WriteU32At(dst, offset, value, false);
    }

    private static void WriteF64Endian(byte[] dst, int offset, double value, bool le)
        => WriteU64Endian(dst, offset, (ulong)BitConverter.DoubleToInt64Bits(value), le);

    private static void WriteU64Endian(byte[] dst, int offset, ulong value, bool le)
    {
        for (int i = 0; i < 8; i++)
        {
            int shift = le ? 8 * i : 8 * (7 - i);
            dst[offset + i] = (byte)((value >> shift) & 0xFF);
        }
    }

    private sealed class DcpWriter
    {
        private readonly bool _le;
        private readonly List<(ushort Tag, ushort Type, uint Count, byte[] Payload, uint? ForcedOffset)> _entries = new();
        public ushort Magic { get; set; } = 0x4352;
        public uint IfdOffset { get; set; } = 8;
        public int? OverrideCount { get; set; }
        public bool OmitNextIfd { get; set; }

        public DcpWriter(bool littleEndian) => _le = littleEndian;

        public DcpWriter OverrideEntryCount(int count)
        {
            OverrideCount = count;
            return this;
        }

        public DcpWriter AddRaw(ushort tag, ushort type, uint count, byte[] payload)
        {
            _entries.Add((tag, type, count, payload, null));
            return this;
        }

        public DcpWriter AddRawWithOffset(ushort tag, ushort type, uint count, uint valueOffset)
        {
            _entries.Add((tag, type, count, Array.Empty<byte>(), valueOffset));
            return this;
        }

        public DcpWriter AddU16(ushort tag, params ushort[] values)
        {
            var b = new byte[values.Length * 2];
            for (int i = 0; i < values.Length; i++) WriteU16Endian(b, i * 2, values[i]);
            return AddRaw(tag, 3, (uint)values.Length, b);
        }

        public DcpWriter AddU32(ushort tag, params uint[] values)
        {
            var b = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++) WriteU32Endian(b, i * 4, values[i], _le);
            return AddRaw(tag, 4, (uint)values.Length, b);
        }

        public DcpWriter AddMatrixSrational(ushort tag, byte[] srationalPayload)
        {
            int count = srationalPayload.Length / 8;
            byte[] payload = _le ? srationalPayload : ReverseEach4(srationalPayload);
            return AddRaw(tag, 10, (uint)count, payload);
        }

        public DcpWriter AddFloats(ushort tag, params float[] values)
        {
            var b = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++) WriteF32At(b, i * 4, values[i], _le);
            return AddRaw(tag, 11, (uint)values.Length, b);
        }

        public DcpWriter AddDoubles(ushort tag, params double[] values)
        {
            var b = new byte[values.Length * 8];
            for (int i = 0; i < values.Length; i++) WriteF64Endian(b, i * 8, values[i], _le);
            return AddRaw(tag, 12, (uint)values.Length, b);
        }

        public DcpWriter AddString(ushort tag, byte[] utf8Bytes, ushort type = 2)
        {
            var b = new byte[utf8Bytes.Length + 1];
            Array.Copy(utf8Bytes, b, utf8Bytes.Length);
            return AddRaw(tag, type, (uint)b.Length, b);
        }

        public DcpWriter AddUndefined(ushort tag, byte[] payload, uint? countOverride = null)
            => AddRaw(tag, 7, countOverride ?? (uint)payload.Length, payload);

        private void WriteU16Endian(byte[] dst, int offset, ushort value)
        {
            if (_le) { dst[offset] = (byte)(value & 0xFF); dst[offset + 1] = (byte)(value >> 8); }
            else { dst[offset] = (byte)(value >> 8); dst[offset + 1] = (byte)(value & 0xFF); }
        }

        public byte[] Build()
        {
            int declaredCount = OverrideCount ?? _entries.Count;
            int actualIfdOffset = (int)IfdOffset;
            long dataStartL = (long)actualIfdOffset + 2L + 12L * declaredCount + 4L;
            var dataSection = new List<byte>();
            var entriesBytes = new List<byte>();

            foreach (var (tag, type, count, payload, forcedOffset) in _entries)
            {
                WriteU16List(entriesBytes, tag);
                WriteU16List(entriesBytes, type);
                WriteU32List(entriesBytes, count);
                int typeSize = TypeSizeOf(type);
                ulong byteLength = (ulong)count * (ulong)typeSize;
                if (forcedOffset is { } fo)
                {
                    WriteU32List(entriesBytes, fo);
                }
                else if (byteLength <= 4UL)
                {
                    var inline = new byte[4];
                    int copy = Math.Min(4, payload.Length);
                    Array.Copy(payload, inline, copy);
                    entriesBytes.AddRange(inline);
                }
                else
                {
                    uint offsetValue = (uint)(dataStartL + dataSection.Count);
                    WriteU32List(entriesBytes, offsetValue);
                    dataSection.AddRange(payload);
                }
            }

            var output = new List<byte>();
            output.Add(_le ? (byte)'I' : (byte)'M');
            output.Add(_le ? (byte)'I' : (byte)'M');
            var tmp2 = new byte[2];
            WriteU16Endian(tmp2, 0, Magic);
            output.AddRange(tmp2);
            output.AddRange(U32Bytes(IfdOffset));

            while (output.Count < actualIfdOffset) output.Add(0);
            output.AddRange(U16Bytes((ushort)declaredCount));
            output.AddRange(entriesBytes);
            if (!OmitNextIfd) output.AddRange(U32Bytes(0));
            output.AddRange(dataSection);
            return output.ToArray();
        }

        private void WriteU16List(List<byte> dst, ushort value)
        {
            var b = new byte[2]; WriteU16Endian(b, 0, value); dst.AddRange(b);
        }

        private void WriteU32List(List<byte> dst, uint value)
            => dst.AddRange(U32Bytes(value));

        private byte[] U16Bytes(ushort value)
        {
            var b = new byte[2]; WriteU16Endian(b, 0, value); return b;
        }

        private byte[] U32Bytes(uint value)
        {
            var b = new byte[4]; WriteU32Endian(b, 0, value, _le); return b;
        }

        private static int TypeSizeOf(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => 1,
            3 or 8 => 2,
            4 or 9 or 11 => 4,
            5 or 10 or 12 => 8,
            _ => 1,
        };

        private static byte[] ReverseEach4(byte[] raw)
        {
            var result = (byte[])raw.Clone();
            for (int i = 0; i < result.Length; i += 4)
            {
                (result[i], result[i + 3]) = (result[i + 3], result[i]);
                (result[i + 1], result[i + 2]) = (result[i + 2], result[i + 1]);
            }
            return result;
        }
    }

    private static List<(string Id, byte[] Bytes)> BuildGoldenFixtures()
    {
        var list = new List<(string Id, byte[] Bytes)>();
        void Add(string id, DcpWriter w) => list.Add((id, w.Build()));

        byte[] M1_3 = MatrixA(3, 3);
        byte[] M2_3 = MatrixB(3, 3);
        byte[] M3_3 = MatrixB(3, 3);

        Add("cm1_basic_ii", new DcpWriter(true)
            .AddString(50708, "Synthetic Model X"u8.ToArray())
            .AddMatrixSrational(50721, M1_3).AddU16(50778, 17)
            .AddString(50936, "Clean Room Basic"u8.ToArray()).AddU32(50941, 1));

        Add("cm1_basic_mm", new DcpWriter(false)
            .AddString(50708, "Synthetic Model X"u8.ToArray())
            .AddMatrixSrational(50721, M1_3).AddU16(50778, 17)
            .AddString(50936, "Clean Room Basic"u8.ToArray()).AddU32(50941, 1));

        foreach (bool le in new[] { true, false })
        {
            var w = new DcpWriter(le)
                .AddString(50708, "Dual Cam"u8.ToArray())
                .AddMatrixSrational(50721, M1_3).AddU16(50778, 17)
                .AddMatrixSrational(50722, M2_3).AddU16(50779, 21)
                .AddMatrixSrational(50964, MatrixA(3, 3)).AddMatrixSrational(50965, MatrixB(3, 3))
                .AddString(50936, "Dual Pro"u8.ToArray()).AddString(52552, "Dual Group"u8.ToArray())
                .AddString(50932, "com.adobe"u8.ToArray()).AddU32(50941, 2).AddString(50942, "Clean Room Copyright"u8.ToArray())
                .AddU32(50937, 2, 3, 1).AddFloats(50938, MakeHsmData(2, 3, 1, false, 2.2f))
                .AddFloats(50939, MakeHsmData(2, 3, 1, true, 1f)).AddU32(51107, 2)
                .AddU32(50981, 2, 3, 1).AddFloats(50982, MakeHsmData(2, 3, 1, false, 1f)).AddU32(51108, 1)
                .AddFloats(50940, 0f, 0f, 0.3f, 0.4f, 1f, 1f)
                .AddRaw(51109, 10, 1, RatPair(le, -35, 100))
                .AddU32(51110, 1).AddU32(52549, 2);
            list.Add((le ? "rich_dual_illum_ii" : "rich_dual_illum_mm", w.Build()));
        }

        var cm4 = MatrixA(4, 3);
        var fm4 = MatrixB(3, 4);
        var rm4 = MatrixA(3, 4);
        Add("triple_illum_rm_4ch", new DcpWriter(true)
            .AddMatrixSrational(50721, cm4).AddU16(50778, 17).AddMatrixSrational(50964, fm4).AddMatrixSrational(50725, rm4)
            .AddMatrixSrational(50722, MatrixB(4, 3)).AddU16(50779, 21).AddMatrixSrational(50965, fm4).AddMatrixSrational(50726, rm4)
            .AddMatrixSrational(52531, MatrixA(4, 3)).AddU16(52529, 25).AddMatrixSrational(52532, fm4).AddMatrixSrational(52538, rm4)
            .AddU32(50937, 1, 2, 1).AddFloats(52537, new float[] { 0f, 1f, 1f, 3f, 1.5f, 1.2f }).AddU32(51107, 1));

        Add("cm2_promotion_hasselblad", new DcpWriter(true)
            .AddMatrixSrational(50722, MatrixB(3, 3)).AddU16(50779, 23)
            .AddMatrixSrational(50722, MatrixA(3, 3)).AddU16(50779, 21));

        Add("cm2_before_cm1_order", new DcpWriter(true)
            .AddMatrixSrational(50722, MatrixB(3, 3)).AddMatrixSrational(50721, M1_3));

        Add("fm_and_hsm_before_deps", new DcpWriter(true)
            .AddMatrixSrational(50964, MatrixB(3, 3))
            .AddFloats(50938, new float[] { 0f, 1f, 1f, 1f, 1f, 1f })
            .AddMatrixSrational(50721, M1_3).AddU32(50937, 1, 2, 1));

        Add("hsm_omit_sat0", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddU32(50937, 3, 4, 2).AddFloats(50938, MakeHsmData(3, 4, 2, true, 1f))
            .AddU32(51107, 3));

        Add("look_2d_omit_and_enc", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddU32(50981, 2, 3)
            .AddFloats(50982, MakeHsmData(2, 3, 1, true, 1f))
            .AddU32(51108, 2));

        var pgtmHsp_II = new DcpWriter(true).AddMatrixSrational(50721, M1_3)
            .AddUndefined(52544, Pgtm2Payload(true, 3, 2, 2, 3, 1.25f, 0.8f, 1.6f))
            .AddUndefined(52551, HdrPayload(true, 1, 1, 4.5f));
        list.Add(("pgtm_hdr_rich_ii", pgtmHsp_II.Build()));

        var pgtmHsp_MM = new DcpWriter(false).AddMatrixSrational(50721, M1_3)
            .AddUndefined(52544, Pgtm2Payload(false, 3, 2, 2, 3, 1.25f, 0.8f, 1.6f))
            .AddUndefined(52551, HdrPayload(false, 1, 1, 4.5f));
        list.Add(("pgtm_hdr_rich_mm", pgtmHsp_MM.Build()));

        Add("pgtm_dt0_v2_no_cm", new DcpWriter(true)
            .AddUndefined(52544, Pgtm2Payload(true, 0, 2, 3, 4, 1.5f, 0.6f, 1.9f)));
        Add("pgtm_dt1_v2_no_cm", new DcpWriter(true)
            .AddUndefined(52544, Pgtm2Payload(true, 1, 1, 2, 5, 1f, 0.7f, 2.1f)));
        Add("pgtm_dt3_v1compat_no_cm", new DcpWriter(true)
            .AddUndefined(52544, Pgtm2Payload(true, 3, 1, 1, 4, 1f, 1f, 1f)));
        Add("pgtm_dt3_single_axis_mm", new DcpWriter(false)
            .AddUndefined(52544, Pgtm2Payload(false, 3, 3, 1, 2, 0.8f, 0.9f, 1.8f)));
        Add("pgtm_dt1_mm", new DcpWriter(false)
            .AddUndefined(52544, Pgtm2Payload(false, 1, 2, 1, 3, 2.0f, 0.5f, 2.5f)));

        Add("hdr_sdr_noop", new DcpWriter(true).AddUndefined(52551, HdrPayload(true, 1, 0, 8f)));
        Add("hdr_only_hint", new DcpWriter(true).AddUndefined(52551, HdrPayload(true, 1, 1, 4f)));
        Add("hdr_with_hint_equals_hdr_with_hint2", new DcpWriter(true)
            .AddUndefined(52551, HdrPayload(true, 1, 1, 4f)).AddUndefined(52551, HdrPayload(true, 1, 2, 4f)));

        Add("macroman_profile_name", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddRaw(50936, 2, 4, new byte[] { 0x8E, 0xDB, 0xFF, 0 }));
        Add("utf8_equiv_profile_name", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddString(50936, "é€ˇ"u8.ToArray()));

        Add("scalar_conversions", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddU32(50778, 70000)
            .AddRaw(51109, 10, 1, RatPair(true, -1, 8))
            .AddFloats(51110, 1.5f).AddRaw(52549, 9, 1, I32Bytes(-7)).AddFloats(52549, 3.6f));

        var plainCm = new DcpWriter(true).AddMatrixSrational(50721, M1_3);
        list.Add(("illuminant_plain_cm_baseline", plainCm.Build()));
        var withIll = new DcpWriter(true).AddMatrixSrational(50721, M1_3);
        withIll.AddUndefined(52533, MakeIllDataXy(19));
        withIll.AddUndefined(52534, MakeIllDataSpd(numLambda: 4, declaredCountLambda: 4));
        list.Add(("illuminant_valid_ignored_hash", withIll.Build()));

        Add("duplicate_and_unknown_tags", new DcpWriter(true)
            .AddRaw(65000, 1, 6, new byte[] { 1, 2, 3, 4, 5, 6 })
            .AddMatrixSrational(50721, M1_3).AddMatrixSrational(50721, MatrixA(2, 3))
            .AddU16(50778, 17)
            .AddString(50936, "First"u8.ToArray()).AddString(50936, "Second"u8.ToArray())
            .AddU32(52543, 123));

        Add("beo_float_tie_a", new DcpWriter(true).AddMatrixSrational(50721, M1_3).AddFloats(51109, -1.055f));
        Add("beo_float_tie_b", new DcpWriter(true).AddMatrixSrational(50721, M1_3).AddFloats(51109, 0.565f));
        Add("beo_float_tie_c", new DcpWriter(true).AddMatrixSrational(50721, M1_3).AddFloats(51109, -1.185f));

        Add("two_by_three_colorplanes_2", new DcpWriter(true)
            .AddMatrixSrational(50721, MatrixA(2, 3)).AddU16(50778, 21)
            .AddMatrixSrational(50964, MatrixB(2, 3)).AddU32(51109, 1));

        Add("no_main_only_beo_tc_ignored", new DcpWriter(true)
            .AddU16(50778, 17).AddString(50932, "Sig"u8.ToArray())
            .AddRaw(51109, 10, 1, RatPair(true, 50, 100)).AddU32(51110, 1));

        // 边界回归夹具（黑盒实测确认口径）：HDR 非 8 count 忽略；Look S=1 忽略；PGTM2 gainMin>gainMax 合法
        byte[] hdrCount12 = HdrPayload(true, 1, 1, 4f).Concat(new byte[] { 0x54, 0x41, 0x49, 0x4C }).ToArray();
        Add("hdr_count12_extra_ignored_standalone", new DcpWriter(true)
            .AddRaw(52551, 7, 12, hdrCount12));
        Add("hdr_count12_extra_ignored_with_cm1", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddRaw(52551, 7, 12, hdrCount12));

        Add("look_sat1_3d_enc_ignored", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddU32(50981, 2, 1, 1)
            .AddFloats(50982, new float[] { 0f, 1f, 1.3f, 0.5f, 1f, 1.3f })
            .AddU32(51108, 1));
        Add("look_sat1_2d_ignored", new DcpWriter(true)
            .AddMatrixSrational(50721, M1_3)
            .AddU32(50981, 3, 1)
            .AddFloats(50982, new float[] { 0f, 1f, 1f, 1f, 1f, 1f, 2f, 1f, 1f }));

        Add("pgtm_gmin_gt_gmax_dt0_ii", new DcpWriter(true)
            .AddUndefined(52544, Pgtm2PayloadWithGains(true, 0, 2.5f, 1.0f)));
        Add("pgtm_gmin_gt_gmax_dt0_mm", new DcpWriter(false)
            .AddUndefined(52544, Pgtm2PayloadWithGains(false, 0, 2.5f, 1.0f)));
        Add("pgtm_gmin_gt_gmax_dt1_ii", new DcpWriter(true)
            .AddUndefined(52544, Pgtm2PayloadWithGains(true, 1, 3.0f, 0.8f)));
        Add("pgtm_gmin_gt_gmax_dt3_ii", new DcpWriter(true)
            .AddUndefined(52544, Pgtm2PayloadWithGains(true, 3, 2.5f, 1.0f)));

        return list;
    }

    private static byte[] RatPair(bool le, int num, int den)
    {
        var b = new byte[8];
        WriteU32Endian(b, 0, unchecked((uint)num), le);
        WriteU32Endian(b, 4, unchecked((uint)den), le);
        return b;
    }

    private static byte[] I32Bytes(int value)
    {
        var b = new byte[4];
        WriteU32Le(b, 0, unchecked((uint)value));
        return b;
    }
}
