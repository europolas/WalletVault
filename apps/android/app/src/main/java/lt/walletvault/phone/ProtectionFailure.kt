package lt.walletvault.phone

import android.security.KeyStoreException
import android.security.keystore.UserNotAuthenticatedException
import android.security.keystore.KeyPermanentlyInvalidatedException
import javax.crypto.AEADBadTagException

/** Diagnostic codes only: never include provider exception messages, inputs, PIN or key data. */
internal class ProtectionFailure(val stage: Stage, cause: Exception) : Exception(describe(stage, cause), cause) {
    enum class Stage(val code: String) { INITIALIZE("WV-K01"), WRAP("WV-K02"), UNWRAP("WV-K03"), PAYLOAD("WV-K04"), SAVE("WV-K05") }
    companion object {
        fun <T> at(stage: Stage, action: () -> T): T = try { action() } catch (failure: ProtectionFailure) { throw failure }
            catch (failure: Exception) { throw ProtectionFailure(stage, failure) }
        private fun describe(stage: Stage, failure: Exception): String {
            val causes = mutableListOf<Throwable>(); var current: Throwable? = failure
            while (current != null && causes.size < 6 && causes.none { it === current }) { causes.add(current); current = current.cause }
            val detail = when {
                causes.any { it is KeyPermanentlyInvalidatedException } -> "The hardware key is no longer valid. Existing factors require their recovery backup."
                causes.any { it is UserNotAuthenticatedException } -> "Android did not authorize this hardware-key operation. Security checks were not bypassed."
                causes.any { it is AEADBadTagException } -> "Storage integrity verification failed. Stored data is unchanged."
                stage == Stage.SAVE -> "Could not safely save phone storage. No response was created."
                else -> "The phone storage protection operation failed. No response was created."
            }
            // Numeric Keystore code and standard class names contain no exception message data.
            val types = causes.joinToString(" > ") { when {
                android.os.Build.VERSION.SDK_INT >= 33 && it is KeyStoreException -> "KeyStoreException(${it.numericErrorCode})"
                it is javax.crypto.IllegalBlockSizeException -> "IllegalBlockSizeException"
                it is UserNotAuthenticatedException -> "UserNotAuthenticatedException"
                it is KeyPermanentlyInvalidatedException -> "KeyPermanentlyInvalidatedException"
                it is AEADBadTagException -> "AEADBadTagException"
                it is java.io.IOException -> "IOException"
                it is java.security.GeneralSecurityException -> "GeneralSecurityException"
                else -> "Exception"
            } }
            return "$detail\n\nCode: ${stage.code}\nDiagnostics: $types"
        }
    }
}
