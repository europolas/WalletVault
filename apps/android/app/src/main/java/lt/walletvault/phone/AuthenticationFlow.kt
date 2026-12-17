package lt.walletvault.phone

import javax.crypto.Cipher

/** One OS operation, one result. Never run a storage/UI continuation inside a system callback
 * or while the credential Activity still owns the foreground. No secrets are saved to Bundle.
 */
internal class AuthenticationFlow(
    private val post: (() -> Unit) -> Unit,
    private val after: (Long, () -> Unit) -> Unit,
    private val ready: () -> Boolean,
    private val launch: (Cipher, String, (Cipher) -> Unit, (String) -> Unit) -> (() -> Unit),
    private val busyChanged: (Boolean) -> Unit,
    private val error: (String) -> Unit
) : AutoCloseable {
    private class Request(val cipher: Cipher, val reason: String, val done: (Cipher) -> Unit) {
        var started = false
        var result: Cipher? = null
        var cancel: (() -> Unit)? = null
        var leftForeground = false
        var returnCheckScheduled = false
    }
    private var current: Request? = null
    val isBusy: Boolean get() = current != null
    fun authenticate(cipher: Cipher, reason: String, done: (Cipher) -> Unit) {
        check(current == null) { "Android authentication is already in progress." }
        current = Request(cipher, reason, done); busyChanged(true); wake()
    }
    fun leftForeground() { current?.leftForeground = true }
    fun wake() { post { advance() } }
    private fun failed(request: Request, message: String) {
        if (current !== request) return
        current = null; request.cancel?.invoke(); busyChanged(false); error(message)
    }
    private fun advance() {
        val request = current ?: return
        if (!ready()) return
        val result = request.result
        if (result != null) {
            current = null; busyChanged(false)
            try { request.done(result) } catch (failure: Exception) { error(failure.message ?: "Phone security operation failed.") }
        } else if (!request.started) {
            request.started = true
            try {
                val cancel = launch(request.cipher, request.reason, { approved ->
                    if (current === request && request.result == null) {
                        if (approved !== request.cipher) failed(request, "Android returned approval for a different operation. Stored data is unchanged.")
                        else { request.result = approved; wake() }
                    }
                }, { message -> if (current === request && request.result == null) failed(request, message) })
                if (current === request) request.cancel = cancel else cancel()
            } catch (failure: Exception) { failed(request, failure.message ?: "Could not start Android authentication.") }
        } else if (request.leftForeground && !request.returnCheckScheduled) {
            request.returnCheckScheduled = true
            after(5000) {
                if (current === request && request.result == null && ready()) failed(request, "Android did not return an authentication result. Security checks were not bypassed. Scan a new Windows QR code and try again.")
                else if (current === request) request.returnCheckScheduled = false
            }
        }
    }
    override fun close() {
        val old = current; current = null
        old?.cancel?.invoke()
        if (old != null) busyChanged(false)
    }
}
