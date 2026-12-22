using System.Collections.Generic;
using ZXing;
using ZXing.Common;

namespace MAFlow.Services.WireGuard
{
    public static class WgQrHelper
    {
        public static string DecodeQrFromBgra32(byte[] bgraBytes, int width, int height)
        {
            if (bgraBytes == null || width <= 0 || height <= 0) return null;
            if (bgraBytes.Length < width * height * 4) return null;

            var reader = new BarcodeReaderGeneric
            {
                AutoRotate = true,
                Options = new DecodingOptions
                {
                    TryHarder = true,
                    PossibleFormats = new List<BarcodeFormat> { BarcodeFormat.QR_CODE }
                }
            };

            var lum = new RGBLuminanceSource(bgraBytes, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
            var res = reader.Decode(lum);
            return res?.Text;
        }
    }
}
