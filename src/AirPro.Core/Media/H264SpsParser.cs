namespace AirPro.Core.Media;

/// <summary>
/// Parses H.264 (AVC) and H.265 (HEVC) SPS NAL units to extract exact display width & height
/// (including cropping rectangles) so the AirPlay window auto-sizes accurately for portrait & landscape.
/// </summary>
public static class VideoSpsParser
{
    public static bool TryParseH264Sps(ReadOnlySpan<byte> spsNal, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (spsNal.Length < 4) return false;

        try
        {
            byte[] rbsp = RemoveEmulationPrevention(spsNal[1..]);
            var br = new BitReader(rbsp);

            int profileIdc = (int)br.ReadBits(8);
            br.ReadBits(8); // constraint flags
            br.ReadBits(8); // level_idc
            br.ReadUE();    // seq_parameter_set_id

            int chromaFormatIdc = 1;
            if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134)
            {
                chromaFormatIdc = (int)br.ReadUE();
                if (chromaFormatIdc == 3)
                    br.ReadBits(1); // separate_colour_plane_flag
                br.ReadUE(); // bit_depth_luma_minus8
                br.ReadUE(); // bit_depth_chroma_minus8
                br.ReadBits(1); // qpprime_y_zero_transform_bypass_flag
                if (br.ReadBits(1) == 1) // seq_scaling_matrix_present_flag
                {
                    int limit = chromaFormatIdc != 3 ? 8 : 12;
                    for (int i = 0; i < limit; i++)
                    {
                        if (br.ReadBits(1) == 1)
                        {
                            SkipScalingList(ref br, i < 6 ? 16 : 64);
                        }
                    }
                }
            }

            br.ReadUE(); // log2_max_frame_num_minus4
            uint picOrderCntType = br.ReadUE();
            if (picOrderCntType == 0)
            {
                br.ReadUE();
            }
            else if (picOrderCntType == 1)
            {
                br.ReadBits(1);
                br.ReadSE();
                br.ReadSE();
                uint numRef = br.ReadUE();
                for (uint i = 0; i < numRef; i++) br.ReadSE();
            }

            br.ReadUE(); // max_num_ref_frames
            br.ReadBits(1); // gaps_in_frame_num_value_allowed_flag

            int picWidthInMbsMinus1 = (int)br.ReadUE();
            int picHeightInMapUnitsMinus1 = (int)br.ReadUE();
            int frameMbsOnlyFlag = (int)br.ReadBits(1);
            if (frameMbsOnlyFlag == 0)
                br.ReadBits(1); // mb_adaptive_frame_field_flag

            br.ReadBits(1); // direct_8x8_inference_flag

            int cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
            if (br.ReadBits(1) == 1) // frame_cropping_flag
            {
                cropLeft = (int)br.ReadUE();
                cropRight = (int)br.ReadUE();
                cropTop = (int)br.ReadUE();
                cropBottom = (int)br.ReadUE();
            }

            int subWidthC = (chromaFormatIdc == 1 || chromaFormatIdc == 2) ? 2 : 1;
            int subHeightC = chromaFormatIdc == 1 ? 2 : 1;
            int cropUnitX = chromaFormatIdc == 0 ? 1 : subWidthC;
            int cropUnitY = chromaFormatIdc == 0 ? (2 - frameMbsOnlyFlag) : subHeightC * (2 - frameMbsOnlyFlag);

            width = (picWidthInMbsMinus1 + 1) * 16 - (cropLeft + cropRight) * cropUnitX;
            height = (2 - frameMbsOnlyFlag) * (picHeightInMapUnitsMinus1 + 1) * 16 - (cropTop + cropBottom) * cropUnitY;
            return width > 0 && height > 0 && width <= 7680 && height <= 7680;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseHevcSps(ReadOnlySpan<byte> spsNal, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (spsNal.Length < 6) return false;

        try
        {
            // HEVC NAL header is 2 bytes
            byte[] rbsp = RemoveEmulationPrevention(spsNal[2..]);
            var br = new BitReader(rbsp);

            br.ReadBits(4); // sps_video_parameter_set_id
            int maxSubLayersMinus1 = (int)br.ReadBits(3);
            br.ReadBits(1); // sps_temporal_id_nesting_flag

            // profile_tier_level
            br.ReadBits(2); // general_profile_space
            br.ReadBits(1); // general_tier_flag
            br.ReadBits(5); // general_profile_idc
            br.ReadBits(32); // general_profile_compatibility_flag
            br.ReadBits(48); // constraint indicator flags
            br.ReadBits(8); // general_level_idc

            Span<bool> subProfilePresent = stackalloc bool[8];
            Span<bool> subLevelPresent = stackalloc bool[8];
            for (int i = 0; i < maxSubLayersMinus1; i++)
            {
                subProfilePresent[i] = br.ReadBits(1) == 1;
                subLevelPresent[i] = br.ReadBits(1) == 1;
            }
            if (maxSubLayersMinus1 > 0)
            {
                for (int i = maxSubLayersMinus1; i < 8; i++)
                    br.ReadBits(2);
            }
            for (int i = 0; i < maxSubLayersMinus1; i++)
            {
                if (subProfilePresent[i])
                {
                    br.ReadBits(32);
                    br.ReadBits(32);
                    br.ReadBits(24);
                }
                if (subLevelPresent[i])
                    br.ReadBits(8);
            }

            br.ReadUE(); // sps_seq_parameter_set_id
            int chromaFormatIdc = (int)br.ReadUE();
            if (chromaFormatIdc == 3)
                br.ReadBits(1); // separate_colour_plane_flag

            int picWidth = (int)br.ReadUE();
            int picHeight = (int)br.ReadUE();

            if (br.ReadBits(1) == 1) // conformance_window_flag
            {
                int left = (int)br.ReadUE();
                int right = (int)br.ReadUE();
                int top = (int)br.ReadUE();
                int bottom = (int)br.ReadUE();
                int subW = (chromaFormatIdc == 1 || chromaFormatIdc == 2) ? 2 : 1;
                int subH = chromaFormatIdc == 1 ? 2 : 1;
                picWidth -= (left + right) * subW;
                picHeight -= (top + bottom) * subH;
            }

            width = picWidth;
            height = picHeight;
            return width > 0 && height > 0 && width <= 7680 && height <= 7680;
        }
        catch
        {
            return false;
        }
    }

    private static void SkipScalingList(ref BitReader br, int size)
    {
        int lastScale = 8, nextScale = 8;
        for (int j = 0; j < size; j++)
        {
            if (nextScale != 0)
            {
                int delta = br.ReadSE();
                nextScale = (lastScale + delta + 256) % 256;
            }
            lastScale = nextScale == 0 ? lastScale : nextScale;
        }
    }

    private static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> src)
    {
        var dst = new byte[src.Length];
        int outLen = 0;
        int zeros = 0;
        for (int i = 0; i < src.Length; i++)
        {
            byte b = src[i];
            if (zeros == 2 && b == 0x03)
            {
                zeros = 0;
                continue;
            }
            dst[outLen++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return dst[..outLen];
    }

    private struct BitReader
    {
        private readonly byte[] _data;
        private int _bitPos;

        public BitReader(byte[] data)
        {
            _data = data;
            _bitPos = 0;
        }

        public ulong ReadBits(int count)
        {
            ulong val = 0;
            for (int i = 0; i < count; i++)
            {
                int byteIdx = _bitPos >> 3;
                int bitIdx = 7 - (_bitPos & 7);
                _bitPos++;
                val = (val << 1) | (uint)((_data[byteIdx] >> bitIdx) & 1);
            }
            return val;
        }

        public uint ReadUE()
        {
            int leadingZeros = 0;
            while (ReadBits(1) == 0 && leadingZeros < 32)
                leadingZeros++;
            if (leadingZeros == 0) return 0;
            return (uint)((1UL << leadingZeros) - 1 + ReadBits(leadingZeros));
        }

        public int ReadSE()
        {
            uint ue = ReadUE();
            int val = (int)((ue + 1) >> 1);
            return (ue & 1) == 1 ? val : -val;
        }
    }
}
