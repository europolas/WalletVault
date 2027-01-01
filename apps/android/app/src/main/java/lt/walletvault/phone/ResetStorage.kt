package lt.walletvault.phone
import android.content.SharedPreferences
import android.util.AtomicFile
/** Called only after the native core authenticates the paired final commit. */
internal object ResetStorage {
    // The KTX edit block returns Unit. A reset receipt requires the actual disk write result.
    fun clearSettings(openEditor: () -> SharedPreferences.Editor): Boolean =
        openEditor().clear().commit()

    fun erase(store:AtomicFile,removeDeviceKey:()->Unit,clearPreferences:()->Boolean) {
        store.delete()
        check(!store.baseFile.exists()&&!java.io.File(store.baseFile.path+".bak").exists()&&!java.io.File(store.baseFile.path+".new").exists()){ "Phone reset did not remove its protected store. No completion receipt was sent." }
        removeDeviceKey()
        check(clearPreferences()){ "Phone reset did not clear its settings. No completion receipt was sent." }
    }
}
