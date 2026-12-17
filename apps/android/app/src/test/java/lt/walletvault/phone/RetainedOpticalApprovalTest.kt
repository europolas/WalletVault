package lt.walletvault.phone

import android.os.SystemClock
import android.provider.Settings
import android.util.AtomicFile
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.TextView
import java.io.File
import javax.crypto.spec.SecretKeySpec
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34])
class RetainedOpticalApprovalTest {
    private fun views(view: View): List<View> =
        listOf(view) + if (view is ViewGroup) (0 until view.childCount).flatMap { views(view.getChildAt(it)) } else emptyList()

    @Test fun restoresOnlyAfterAuthenticationAndRejectsExpiredOrAnotherBoot() {
        val app = RuntimeEnvironment.getApplication()
        org.robolectric.Shadows.shadowOf(app).grantPermissions(android.Manifest.permission.HIDE_OVERLAY_WINDOWS)
        val file = AtomicFile(File(app.noBackupFilesDir, "optical-approval.device"))
        val state = AtomicFile(File(app.noBackupFilesDir, "synthetic-phone-state.device"))
        val key = SecretKeySpec(ByteArray(32) { 22 }, "AES")
        val code = "ABCD2345WX67"
        val display = ResponsePresentation.shortDisplay(code).toString()
        Settings.Global.putInt(app.contentResolver, Settings.Global.BOOT_COUNT, 5)
        fun save(boot: Int, deadline: Long) {
            DeviceStorage(state, { key }) { cipher, _, done -> done(cipher) }.use { storage ->
                storage.writeWithApproval("{\"counter\":2}", file, {
                    assertTrue("The updated store is committed before the response can be emitted", state.baseFile.exists())
                    JSONObject().put("code", code).put("deadline", deadline).put("boot", boot).toString()
                }) { }
            }
            assertFalse(file.baseFile.readText().contains(code))
        }
        fun runScreen(shouldRestore: Boolean) {
            val controller = Robolectric.buildActivity(MainActivity::class.java).setup().visible()
            val activity = controller.get()
            var authenticate: (() -> Unit)? = null
            val storage = DeviceStorage(file, { key }, approvalOnly = true) { cipher, _, done ->
                authenticate = { done(cipher) }
            }
            MainActivity::class.java.getDeclaredField("approvalStorage\$delegate").apply { isAccessible = true }.set(activity, lazyOf(storage))
            fun displaysCode() = views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.toString() == display }
            assertFalse(displaysCode())
            views(activity.window.decorView).filterIsInstance<Button>().single { it.text.toString() == "Show approval code" }.performClick()
            assertFalse(displaysCode())
            requireNotNull(authenticate).invoke()
            assertEquals(shouldRestore, displaysCode())
            if (shouldRestore) {
                assertTrue(views(activity.window.decorView).filterIsInstance<TextView>().any { it.text.startsWith("Phone time remaining:") })
                controller.pause()
                assertFalse(displaysCode())
                assertTrue(file.baseFile.exists())
                controller.resume().visible()
                views(activity.window.decorView).filterIsInstance<Button>().single { it.text.toString() == "Dismiss" }.performClick()
            }
            assertFalse(file.baseFile.exists())
            controller.pause().stop().destroy()
        }
        try {
            val now = SystemClock.elapsedRealtime()
            save(5, now + 60_000L); runScreen(true)
            save(4, now + 60_000L); runScreen(false)
            save(5, now - 1L); runScreen(false)
        } finally {
            file.delete(); state.delete()
        }
    }
}
