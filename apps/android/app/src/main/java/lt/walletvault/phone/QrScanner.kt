package lt.walletvault.phone

import com.google.zxing.BarcodeFormat
import com.google.zxing.DecodeHintType
import com.google.zxing.BinaryBitmap
import com.google.zxing.LuminanceSource
import com.google.zxing.ChecksumException
import com.google.zxing.FormatException
import com.google.zxing.Reader
import com.google.zxing.Result
import com.google.zxing.ReaderException
import com.google.zxing.ResultMetadataType
import com.google.zxing.ResultPointCallback
import com.google.zxing.common.GlobalHistogramBinarizer
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.multi.qrcode.QRCodeMultiReader
import com.google.zxing.qrcode.QRCodeReader
import com.google.zxing.qrcode.detector.Detector
import com.journeyapps.barcodescanner.DecoderFactory
import com.journeyapps.barcodescanner.MixedDecoder
import com.journeyapps.barcodescanner.Size
import com.journeyapps.barcodescanner.camera.FitCenterStrategy

/** Session-only counters: never retains frame images, text, raw bytes or ciphertext. */
internal class ScanDiagnostics {
    private var frames = 0L
    private var candidates = 0L
    private var checksumFailures = 0L
    private var formatFailures = 0L
    private var decoded = 0L
    private var lastBytes = 0
    private var lastVersion = 0
    private var lastEcc = "unknown"
    @Synchronized fun frame() { frames++ }
    @Synchronized fun candidate() { candidates++ }
    @Synchronized fun checksumFailure() { checksumFailures++ }
    @Synchronized fun formatFailure() { formatFailures++ }
    @Synchronized fun version(dimension: Int) { if (dimension in 21..177 && (dimension - 17) % 4 == 0) lastVersion = (dimension - 17) / 4 }
    @Synchronized fun success(result: Result) {
        decoded++
        lastBytes = (result.resultMetadata?.get(ResultMetadataType.BYTE_SEGMENTS) as? List<*>)?.sumOf { (it as? ByteArray)?.size ?: 0 } ?: 0
        val ecc = result.resultMetadata?.get(ResultMetadataType.ERROR_CORRECTION_LEVEL)?.toString()
        lastEcc = if (ecc in setOf("L", "M", "Q", "H")) ecc!! else "unknown"
    }
    @Synchronized fun summary(): String = "Frames $frames · finder candidates $candidates · ECC failures $checksumFailures · format failures $formatFailures · decoded $decoded · bytes $lastBytes · version ${if (lastVersion == 0) "unknown" else lastVersion} · ECC $lastEcc"
}

internal object QrScanner {
    // Prefer sufficient module sampling without oversized camera buffers. Fit-center
    // preserves corners and quiet zones which a wide preview crop can hide.
    fun previewStrategy() = object : FitCenterStrategy() {
        override fun getScore(size: Size, desired: Size): Float {
            val area = size.width.toLong() * size.height
            val score = super.getScore(size, desired)
            return if (area in 1_000_000L..2_100_000L) score * 2f else if (area > 2_100_000L) score * .15f else score * .5f
        }
    }
    fun compactPacket(result: Result): ByteArray? {
        val segments = result.resultMetadata?.get(ResultMetadataType.BYTE_SEGMENTS) as? List<*> ?: return null
        val bytes = segments.singleOrNull() as? ByteArray ?: return null
        if (bytes.size !in 4..2953 || !bytes.copyOfRange(0, 4).contentEquals(byteArrayOf(87, 86, 81, 52))) return null
        return bytes
    }

    fun decoder(diagnostics: ScanDiagnostics = ScanDiagnostics()) = DecoderFactory { base ->
        val hints = HashMap<DecodeHintType, Any>()
        base.forEach { (key, value) -> if (value != null) hints[key] = value }
        hints[DecodeHintType.POSSIBLE_FORMATS] = listOf(BarcodeFormat.QR_CODE)
        hints[DecodeHintType.TRY_HARDER] = true
        hints[DecodeHintType.CHARACTER_SET] = "UTF-8"
        val originalCallback = hints[DecodeHintType.NEED_RESULT_POINT_CALLBACK] as? ResultPointCallback
        hints[DecodeHintType.NEED_RESULT_POINT_CALLBACK] = ResultPointCallback { point -> diagnostics.candidate(); originalCallback?.foundPossibleResultPoint(point) }
        val qr = QRCodeReader()
        val reader = object : Reader {
            override fun decode(bitmap: BinaryBitmap): Result = decode(bitmap, hints)
            override fun decode(bitmap: BinaryBitmap, supplied: Map<DecodeHintType, *>?): Result {
                try {
                    val result = qr.decode(bitmap, supplied ?: hints)
                    // ZXing's public result omits the symbol version. A successful
                    // frame gets one bounded metadata-only detector pass, never a log.
                    try { diagnostics.version(Detector(bitmap.blackMatrix).detect(supplied ?: hints).bits.width) } catch (_: ReaderException) { }
                    return result
                }
                catch (error: ChecksumException) { diagnostics.checksumFailure(); throw error }
                catch (error: FormatException) { diagnostics.formatFailure(); throw error }
            }
            override fun reset() = qr.reset()
        }
        object : MixedDecoder(reader) {
            private var frameNumber = 0
            override fun decode(source: LuminanceSource): Result? {
                diagnostics.frame(); frameNumber++
                // Keep local/adaptive and inverted camera decoding first. Small,
                // high-contrast screen modules can also benefit from a global threshold.
                super.decode(source)?.let { diagnostics.success(it); return it }
                super.decode(BinaryBitmap(GlobalHistogramBinarizer(source)))?.let { diagnostics.success(it); return it }
                // A dense encrypted payload can resemble additional finder patterns.
                // Try candidate triples rather than accepting only the first detector set.
                // Bound the expensive candidate-triple pass so slower cameras keep up.
                if (frameNumber % 4 != 0) return null
                return try {
                    QRCodeMultiReader().decodeMultiple(BinaryBitmap(HybridBinarizer(source)), hints).singleOrNull()?.also(diagnostics::success)
                } catch (_: ReaderException) { null }
            }
        }
    }
}
