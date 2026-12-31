package local.strata

import java.io.*
import org.json.JSONObject
import java.util.UUID

fun id() = UUID.randomUUID().toString()
data class Frame(val op:String,val request:String,val args:JSONObject,val data:ByteArray)
interface FrameSender {
    fun send(op:String,request:String=id(),args:JSONObject=JSONObject(),data:ByteArray=byteArrayOf(),seq:Int=0)
}

interface FrameChannel : FrameSender {
    fun read(): Frame
}

class Wire(input:InputStream,output:OutputStream) : FrameChannel {
    private val reader = DataInputStream(input)
    private val writer = DataOutputStream(output)
    private val incoming = mutableMapOf<String,Int>()
    @Synchronized override fun send(op:String, request:String, args:JSONObject, data:ByteArray, seq:Int) {
        val h=JSONObject().put("op",op).put("v",1).put("request",request)
            .put("args",args).put("bytes",data.size).put("seq",seq).toString().toByteArray()
        require(h.size<=16384 && data.size<=32768)
        writer.writeInt(h.size)
        writer.write(h)
        writer.write(data)
        writer.flush()
    }
    override fun read():Frame {
        fun bytes(n:Int,max:Int):ByteArray {
            require(n in 0..max)
            return ByteArray(n).also {reader.readFully(it)}
        }
        val h=JSONObject(bytes(reader.readInt(),16384).decodeToString())
        val r=h.getString("request")
        val s=h.getInt("seq")
        require(h.getInt("v")==1 && s==(incoming[r]?:0))
        val op=h.getString("op")
        if(op in listOf("done","error","pong","hello","echo")) incoming.remove(r) else incoming[r]=s+1
        return Frame(op,r,h.getJSONObject("args"),bytes(h.getInt("bytes"),32768))
    }
}
