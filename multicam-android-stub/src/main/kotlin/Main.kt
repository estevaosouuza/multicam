import kotlinx.serialization.*
import kotlinx.serialization.json.*
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.nio.charset.StandardCharsets
import java.util.*
import kotlin.concurrent.fixedRateTimer

@Serializable
data class Announce(
    val type: String = "announce",
    val device_id: String,
    val name: String,
    val ip: String,
    val battery: Int,
    val temperature: Double,
    val wifi_rssi: Int,
    val resolutions: List<String>,
    val fps: List<Int>,
    val codecs: List<String>,
    val timestamp: Long
)

@Serializable
data class TimeRequest(val type: String, val nonce: String, val t0: Long)

@Serializable
data class TimeResponse(val type: String = "time_response", val nonce: String, val t1: Long, val t2: Long)

fun main() {
    val port = 54321
    val socket = DatagramSocket()
    socket.broadcast = true
    socket.soTimeout = 0

    val hostname = InetAddress.getLocalHost().hostName
    val ip = InetAddress.getLocalHost().hostAddress
    val id = UUID.randomUUID().toString()

    val json = Json { encodeDefaults = true }

    // periodic announce every 3s
    fixedRateTimer("announce", initialDelay = 0L, period = 3000L) {
        val announce = Announce(
            device_id = id,
            name = "stub-$hostname",
            ip = ip,
            battery = (50..100).random(),
            temperature = (30..40).random() + Random().nextDouble(),
            wifi_rssi = (-80..-40).random(),
            resolutions = listOf("360p","720p","1080p"),
            fps = listOf(15,30,60),
            codecs = listOf("h264"),
            timestamp = System.currentTimeMillis()
        )
        val data = json.encodeToString(announce).toByteArray(StandardCharsets.UTF_8)
        val packet = DatagramPacket(data, data.size, InetAddress.getByName("255.255.255.255"), port)
        socket.send(packet)
        println("[announce] sent id=$id ip=$ip")
    }

    // listen loop
    val buf = ByteArray(8192)
    while (true) {
        val packet = DatagramPacket(buf, buf.size)
        socket.receive(packet)
        val msg = String(packet.data, packet.offset, packet.length, StandardCharsets.UTF_8)
        try {
            val elem = json.parseToJsonElement(msg)
            val type = elem.jsonObject["type"]?.jsonPrimitive?.content
            when (type) {
                "probe" -> {
                    println("[probe] received from ${packet.address}")
                    val resp = buildJsonObject {
                        put("type","probe_response")
                        put("device_id", id)
                        put("name","stub-$hostname")
                        put("timestamp", System.currentTimeMillis())
                    }
                    val data = json.encodeToString(resp).toByteArray(StandardCharsets.UTF_8)
                    val respPacket = DatagramPacket(data, data.size, packet.address, packet.port)
                    socket.send(respPacket)
                }
                "time_request" -> {
                    val nonce = elem.jsonObject["nonce"]!!.jsonPrimitive.content
                    val t1 = System.currentTimeMillis()
                    val t2 = System.currentTimeMillis()
                    val resp = TimeResponse(nonce = nonce, t1 = t1, t2 = t2)
                    val data = json.encodeToString(resp).toByteArray(StandardCharsets.UTF_8)
                    val respPacket = DatagramPacket(data, data.size, packet.address, packet.port)
                    socket.send(respPacket)
                    println("[time_response] nonce=$nonce t1=$t1 t2=$t2 -> ${packet.address}")
                }
                else -> {
                    // ignore
                }
            }
        } catch (ex: Exception) {
            println("parse error: ${ex.message} msg=$msg")
        }
    }
}
