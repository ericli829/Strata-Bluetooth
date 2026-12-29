package local.strata

import android.content.*
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.ParcelFileDescriptor
import android.os.storage.StorageManager
import android.provider.OpenableColumns
import java.io.File
import java.io.FileNotFoundException

internal const val FULL_SCOPE="strata-storage://volumes"
internal fun allFilesGranted()=Build.VERSION.SDK_INT>=30 && Environment.isExternalStorageManager()

internal fun safeStorageParts(path:String):List<String>{
    val parts=relativeParts(path)
    val first=parts.firstOrNull()?.lowercase()
    require(first!=".android_secure" && !(first=="android" &&
        parts.getOrNull(1)?.lowercase() in setOf("data","obb","sandbox"))){"受系统保护的目录"}
    return parts
}

// Volume aliases are generated locally. Never interpret a model-supplied absolute path.
internal fun volumes(ctx:Context):Map<String, File>{
    check(folder(ctx)?.toString()==FULL_SCOPE && Build.VERSION.SDK_INT>=30){"所有文件授权未开启或已撤销"}
    if(Build.VERSION.SDK_INT<30)return emptyMap()
    return buildMap {
        for(volume in requireNotNull(ctx.getSystemService(StorageManager::class.java)).storageVolumes){
            val dir=volume.directory ?: continue
            val name=if(volume.isPrimary)"primary" else volume.uuid ?: continue
            if(dir.isDirectory && dir.canRead())put(name,dir.canonicalFile)
        }
    }
}

internal fun storageFile(ctx:Context,doc:String):File{
    val parts=relativeParts(doc)
    val base=volumes(ctx)[parts.first()] ?: error("存储卷不可用")
    val tail=parts.drop(1).joinToString("/")
    val file=safeStorageParts(tail).fold(base){ parent,name->File(parent,name) }
    check(file.canonicalFile==file && file.canRead()){"路径越界、链接或系统拒绝读取"}
    return file
}

// An external viewer gets only one registered, revalidated URI with a temporary read grant.
class ReadAttachmentProvider:ContentProvider(){
    override fun onCreate()=true
    private fun resolve(uri:Uri):Pair<Attachment,File>{
        val ctx=requireNotNull(context)
        val a=Attachments.find(ctx,uri.lastPathSegment.orEmpty()) ?: throw FileNotFoundException()
        if(a.data.optString("tree")!=FULL_SCOPE)throw FileNotFoundException()
        val file=storageFile(ctx,a.data.getString("doc"))
        if(!file.isFile || file.name!=a.name || file.length()!=a.size || file.lastModified()!=a.data.optLong("modified"))
            throw FileNotFoundException("引用失效，请重新检索")
        return a to file
    }
    override fun getType(uri:Uri)=resolve(uri).first.mime
    override fun openFile(uri:Uri,mode:String):ParcelFileDescriptor{
        if(mode!="r")throw SecurityException("只读")
        return ParcelFileDescriptor.open(resolve(uri).second,ParcelFileDescriptor.MODE_READ_ONLY)
    }
    override fun query(uri:Uri,projection:Array<out String>?,selection:String?,selectionArgs:Array<out String>?,sortOrder:String?):Cursor{
        val a=resolve(uri).first
        val cols=projection?.toList() ?: listOf(OpenableColumns.DISPLAY_NAME,OpenableColumns.SIZE)
        return MatrixCursor(cols.toTypedArray()).apply {
            addRow(cols.map { when(it){ OpenableColumns.DISPLAY_NAME -> a.name; OpenableColumns.SIZE -> a.size; else -> null } })
        }
    }
    override fun insert(uri:Uri,values:ContentValues?):Uri?=throw SecurityException("只读")
    override fun delete(uri:Uri,selection:String?,selectionArgs:Array<out String>?):Int=throw SecurityException("只读")
    override fun update(uri:Uri,values:ContentValues?,selection:String?,selectionArgs:Array<out String>?):Int=throw SecurityException("只读")
}
