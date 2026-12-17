package lt.walletvault.phone
import android.app.KeyguardManager
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.TextView
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import java.io.File
@RunWith(RobolectricTestRunner::class)
@Config(sdk=[34])
class ResetSettingsTest {
 private fun all(v:View):List<View> = listOf(v)+if(v is ViewGroup)(0 until v.childCount).flatMap {all(v.getChildAt(it))}else emptyList()
 @Test fun phoneResetSettingsRequirePcRequestAndCannotEraseLocally(){
  val app=RuntimeEnvironment.getApplication();shadowOf(app).grantPermissions("android.permission.HIDE_OVERLAY_WINDOWS");shadowOf(app.getSystemService(android.content.Context.KEYGUARD_SERVICE) as KeyguardManager).setIsDeviceSecure(true)
  val controller=Robolectric.buildActivity(MainActivity::class.java).setup().visible();val activity=controller.get();val marker=File(activity.filesDir,"independent-test-copy");marker.writeText("synthetic preserved file")
  all(activity.window.decorView).filterIsInstance<android.widget.ImageButton>().single {it.contentDescription=="Settings"}.performClick()
  assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any {it.text.contains("Reset is started from Windows")})
  all(activity.window.decorView).filterIsInstance<Button>().single {it.text.toString()=="Reset application"}.performClick()
  assertTrue(all(activity.window.decorView).filterIsInstance<TextView>().any {it.text.contains("paired reset request")})
  assertTrue(marker.exists());marker.delete();controller.pause().stop().destroy()
 }
}
