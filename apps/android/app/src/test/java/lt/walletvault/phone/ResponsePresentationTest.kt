package lt.walletvault.phone

import android.text.Spanned
import android.text.style.ForegroundColorSpan
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class ResponsePresentationTest {
    @Test fun shortResponsePreservesAllTwelveCharactersEvenIfItStartsWithTheOldPrefix() {
        val value = ResponsePresentation.shortDisplay("WV3CABCDEFGH") as Spanned
        assertEquals("WV3C ABCD EFGH", value.toString())
        assertEquals(0, value.getSpans(0, value.length, ForegroundColorSpan::class.java).size)
        assertThrows(IllegalArgumentException::class.java) { ResponsePresentation.shortDisplay("WV3CABC0EFGH") }
    }
    @Test fun onlyTheOptionalFormatLabelIsDimmedWithoutChangingAnyResponseBytes() {
        val code = "WV3C ABCD EFGH IJKL MNOP 2345 67QR"
        val display = ResponsePresentation.display(code, 0xffa3b7ca.toInt(), false) as Spanned
        assertEquals(code, display.toString())
        val spans = display.getSpans(0, code.length, ForegroundColorSpan::class.java)
        assertEquals(1, spans.size); assertEquals(0, display.getSpanStart(spans[0])); assertEquals(4, display.getSpanEnd(spans[0]))
        assertEquals(0, display.getSpans(5, code.length, ForegroundColorSpan::class.java).size)
        assertEquals(0, (ResponsePresentation.display("0123456789abcdef", 0, true) as Spanned).getSpans(0, 16, ForegroundColorSpan::class.java).size)
    }
}
