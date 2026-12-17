package lt.walletvault.phone

import android.text.SpannableString
import android.text.Spanned
import android.text.style.ForegroundColorSpan

/** Dim only the format label. No cryptographic bytes or response groups are removed. */
internal object ResponsePresentation {
    fun shortDisplay(code: String): CharSequence {
        require(code.matches(Regex("[A-Z2-7]{12}"))) { "Invalid short response." }
        // WV3C can be real code data here; never dim or omit the first group.
        return SpannableString(code.chunked(4).joinToString(" "))
    }
    fun display(text: String, muted: Int, confirmation: Boolean): CharSequence {
        val value = SpannableString(text)
        if (!confirmation && (text.startsWith("WV3C ") || text.startsWith("WV3W ")))
            value.setSpan(ForegroundColorSpan(muted), 0, 4, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
        return value
    }
}
