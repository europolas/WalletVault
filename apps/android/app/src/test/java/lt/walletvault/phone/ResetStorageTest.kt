package lt.walletvault.phone
import android.util.AtomicFile
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
@RunWith(RobolectricTestRunner::class)
@Config(sdk=[34])
class ResetStorageTest {
 @Test fun resetRemovesAtomicStoreAndInvokesKeyAndPreferenceRemoval(){val folder=kotlin.io.path.createTempDirectory().toFile();try{val file=AtomicFile(File(folder,"phone-store.device"));file.baseFile.writeText("synthetic protected store");File(file.baseFile.path+".bak").writeText("synthetic previous store");var keyRemoved=false;var preferencesCleared=false;ResetStorage.erase(file,{keyRemoved=true},{preferencesCleared=true;true});assertFalse(file.baseFile.exists());assertFalse(File(file.baseFile.path+".bak").exists());assertTrue(keyRemoved);assertTrue(preferencesCleared)}finally{folder.deleteRecursively()}}
 @Test fun failedKeyRemovalCannotProduceSuccessfulReset(){val folder=kotlin.io.path.createTempDirectory().toFile();try{val file=AtomicFile(File(folder,"phone-store.device"));file.baseFile.writeText("synthetic protected store");var preferencesCleared=false;assertThrows(IllegalStateException::class.java){ResetStorage.erase(file,{error("test device key is unavailable")},{preferencesCleared=true;true})};assertFalse(preferencesCleared)}finally{folder.deleteRecursively()}}
}
