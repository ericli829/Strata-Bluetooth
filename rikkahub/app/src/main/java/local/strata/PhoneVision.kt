package local.strata

import org.json.JSONObject

// Image bytes live only until the next model request. History retains the reference, not base64.
internal object PhoneVision {
    data class Image(val peer:String,val scope:String,val ref:String,val url:String,val created:Long)
    private val tickets=linkedMapOf<String,Image>()
    @Synchronized fun clear()=tickets.clear()
    @Synchronized fun queue(scope:String,ref:String,url:String):String {
        check(Client.connected && Client.peer.isNotEmpty()){"蓝牙已断开"}
        val token=id()
        if(tickets.size>=4)tickets.remove(tickets.keys.first())
        tickets[token]=Image(Client.peer,scope,ref,url,System.nanoTime())
        return JSONObject().put("ref",ref).put("visionTicket",token)
            .put("status","已准备单次视觉输入，仅当本次请求含实际图像时才可描述").toString()
    }
    @Synchronized fun take(token:String,scope:String?):Image? =
        tickets.remove(token)?.takeIf { it.scope==scope && it.peer==Client.peer && Client.connected &&
            System.nanoTime()-it.created in 0L..120_000_000_000L }
}
