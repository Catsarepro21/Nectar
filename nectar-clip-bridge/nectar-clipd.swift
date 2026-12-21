import Foundation
import AppKit
import CryptoKit
import Network

// Nectar Universal Clipboard Bridge for macOS (nectar-clipd)
// Bridges NSPasteboard <-> Nectar WinUI 3 over Tailscale/LAN using HMAC-SHA256.
// Because macOS Universal Clipboard natively syncs NSPasteboard with iPhone/iPad,
// bridging Windows <-> Mac gives seamless Windows <-> Mac <-> iPhone clipboard sync.

struct Config {
    let listenPort: UInt16
    let peerUrl: String
    let secret: String
    let pollIntervalSec: TimeInterval
}

func loadConfig() -> Config {
    let env = ProcessInfo.processInfo.environment
    let port = UInt16(env["NECTAR_CLIP_PORT"] ?? "52917") ?? 52917
    let peer = (env["NECTAR_CLIP_PEER"] ?? "").trimmingCharacters(in: .whitespacesAndNewlines).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
    let secret = (env["NECTAR_CLIP_SECRET"] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
    let poll = TimeInterval(env["NECTAR_CLIP_POLL"] ?? "0.45") ?? 0.45
    return Config(listenPort: port, peerUrl: peer, secret: secret, pollIntervalSec: max(0.2, poll))
}

func sha256Hex(_ data: Data) -> String {
    let digest = SHA256.hash(data: data)
    return digest.map { String(format: "%02x", $0) }.joined()
}

func hmacHex(secret: String, timestamp: String, body: Data) -> String {
    let key = SymmetricKey(data: Data(secret.utf8))
    var msg = Data((timestamp + ".").utf8)
    msg.append(body)
    let mac = HMAC<SHA256>.authenticationCode(for: msg, using: key)
    return mac.map { String(format: "%02x", $0) }.joined()
}

func verifySignature(secret: String, ts: String?, sig: String?, body: Data) -> Bool {
    guard let ts = ts, let sig = sig?.lowercased(), let tsInt = Int64(ts), !secret.isEmpty else {
        return false
    }
    let now = Int64(Date().timeIntervalSince1970)
    if abs(now - tsInt) > 90 { return false }
    let expected = hmacHex(secret: secret, timestamp: ts, body: body)
    let a = Array(expected.utf8)
    let b = Array(sig.utf8)
    guard a.count == b.count else { return false }
    var diff: UInt8 = 0
    for i in 0..<a.count { diff |= a[i] ^ b[i] }
    return diff == 0
}

final class BridgeState {
    let lock = NSLock()
    var lastRemoteHash: String = ""
    var lastRemoteAt: Date = .distantPast
    var lastPushedHash: String = ""
    var lastChangeCount: Int = NSPasteboard.general.changeCount
}

let config = loadConfig()
let state = BridgeState()

if config.secret.isEmpty {
    fputs("nectar-clipd: NECTAR_CLIP_SECRET is required\n", stderr)
    exit(1)
}

func pushToWindows(type: String, payload: Data) {
    guard !config.peerUrl.isEmpty, let url = URL(string: "\(config.peerUrl)/clip") else { return }
    let hash = sha256Hex(payload)

    state.lock.lock()
    if hash == state.lastRemoteHash && Date().timeIntervalSince(state.lastRemoteAt) < 12.0 {
        state.lock.unlock()
        return
    }
    if hash == state.lastPushedHash {
        state.lock.unlock()
        return
    }
    state.lock.unlock()

    let ts = String(Int64(Date().timeIntervalSince1970))
    let sig = hmacHex(secret: config.secret, timestamp: ts, body: payload)

    var req = URLRequest(url: url)
    req.httpMethod = "POST"
    req.timeoutInterval = 5
    req.setValue(ts, forHTTPHeaderField: "X-Nectar-Ts")
    req.setValue(sig, forHTTPHeaderField: "X-Nectar-Sig")
    req.setValue(type, forHTTPHeaderField: "X-Nectar-Type")
    req.setValue(hash, forHTTPHeaderField: "X-Nectar-Hash")
    req.httpBody = payload

    URLSession.shared.dataTask(with: req) { _, resp, _ in
        if let http = resp as? HTTPURLResponse, (200...299).contains(http.statusCode) {
            state.lock.lock()
            state.lastPushedHash = hash
            state.lock.unlock()
        }
    }.resume()
}

func applyFromWindows(type: String, payload: Data) {
    guard !payload.isEmpty else { return }
    let hash = sha256Hex(payload)
    state.lock.lock()
    state.lastRemoteHash = hash
    state.lastRemoteAt = Date()
    state.lock.unlock()

    DispatchQueue.main.sync {
        let pb = NSPasteboard.general
        pb.clearContents()
        if type.hasPrefix("image/") {
            if let img = NSImage(data: payload) {
                pb.writeObjects([img])
            }
        } else if let str = String(data: payload, encoding: .utf8) {
            pb.setString(str, forType: .string)
        }
        state.lock.lock()
        state.lastChangeCount = pb.changeCount
        state.lock.unlock()
    }
}

func sendResponse(conn: NWConnection, status: String, json: String) {
    let body = Data(json.utf8)
    let head = "HTTP/1.1 \(status)\r\nContent-Type: application/json\r\nContent-Length: \(body.count)\r\nConnection: close\r\n\r\n"
    var out = Data(head.utf8)
    out.append(body)
    conn.send(content: out, completion: .contentProcessed { _ in
        conn.cancel()
    })
}

func handleConnection(_ conn: NWConnection) {
    conn.start(queue: .global(qos: .userInitiated))
    var buffer = Data()

    func receiveMore() {
        conn.receive(minimumIncompleteLength: 1, maximumLength: 65536) { data, _, isComplete, error in
            if let data = data, !data.isEmpty {
                buffer.append(data)
            }
            let sep = Data("\r\n\r\n".utf8)
            if let range = buffer.range(of: sep) {
                let headerData = buffer.subdata(in: 0..<range.lowerBound)
                let bodyStart = range.upperBound
                guard let headerStr = String(data: headerData, encoding: .utf8) else {
                    sendResponse(conn: conn, status: "400 Bad Request", json: "{\"ok\":false}")
                    return
                }
                let lines = headerStr.components(separatedBy: "\r\n")
                let reqParts = (lines.first ?? "").split(separator: " ")
                guard reqParts.count >= 2 else {
                    sendResponse(conn: conn, status: "400 Bad Request", json: "{\"ok\":false}")
                    return
                }
                let method = String(reqParts[0]).uppercased()
                let path = String(reqParts[1])
                var headers: [String: String] = [:]
                for line in lines.dropFirst() {
                    if let idx = line.firstIndex(of: ":") {
                        let k = line[..<idx].trimmingCharacters(in: .whitespaces).lowercased()
                        let v = line[line.index(after: idx)...].trimmingCharacters(in: .whitespaces)
                        headers[k] = v
                    }
                }
                let contentLength = Int(headers["content-length"] ?? "0") ?? 0
                if contentLength < 0 || contentLength > 10 * 1024 * 1024 {
                    sendResponse(conn: conn, status: "413 Payload Too Large", json: "{\"ok\":false}")
                    return
                }
                let currentBodyLen = buffer.count - bodyStart
                if currentBodyLen < contentLength && !isComplete && error == nil {
                    receiveMore()
                    return
                }
                let body = contentLength > 0 && buffer.count >= bodyStart + contentLength
                    ? buffer.subdata(in: bodyStart..<(bodyStart + contentLength))
                    : Data()

                if !verifySignature(secret: config.secret, ts: headers["x-nectar-ts"], sig: headers["x-nectar-sig"], body: body) {
                    sendResponse(conn: conn, status: "401 Unauthorized", json: "{\"ok\":false}")
                    return
                }
                if method == "GET" && path == "/health" {
                    let host = Host.current().localizedName ?? "Mac"
                    let payloadObj: [String: Any] = ["ok": true, "host": host]
                    let json = (try? JSONSerialization.data(withJSONObject: payloadObj)).flatMap { String(data: $0, encoding: .utf8) } ?? "{\"ok\":true}"
                    sendResponse(conn: conn, status: "200 OK", json: json)
                    return
                }
                if method == "POST" && path == "/clip" {
                    let clipType = headers["x-nectar-type"] ?? "text/plain"
                    applyFromWindows(type: clipType, payload: body)
                    sendResponse(conn: conn, status: "200 OK", json: "{\"ok\":true}")
                    return
                }
                sendResponse(conn: conn, status: "404 Not Found", json: "{\"ok\":false}")
                return
            }

            if isComplete || error != nil || buffer.count > 16384 {
                conn.cancel()
            } else {
                receiveMore()
            }
        }
    }
    receiveMore()
}

// Start NWListener
let listener = try NWListener(using: .tcp, on: NWEndpoint.Port(rawValue: config.listenPort)!)
listener.newConnectionHandler = handleConnection
listener.start(queue: .global(qos: .userInitiated))

// Lightweight NSPasteboard changeCount watcher (only reads clipboard when integer changeCount increments)
let timer = DispatchSource.makeTimerSource(queue: .main)
timer.schedule(deadline: .now() + config.pollIntervalSec, repeating: config.pollIntervalSec)
timer.setEventHandler {
    let pb = NSPasteboard.general
    let current = pb.changeCount
    state.lock.lock()
    let prev = state.lastChangeCount
    state.lock.unlock()
    if current == prev { return }

    state.lock.lock()
    state.lastChangeCount = current
    state.lock.unlock()

    // Skip concealed / transient password-manager pasteboard items (1Password, Keychain, etc.)
    let types = pb.types ?? []
    if types.contains(NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType")) ||
       types.contains(NSPasteboard.PasteboardType("org.nspasteboard.TransientType")) {
        return
    }

    if let str = pb.string(forType: .string), !str.isEmpty {
        pushToWindows(type: "text/plain", payload: Data(str.utf8))
    } else if let png = pb.data(forType: .png), !png.isEmpty {
        pushToWindows(type: "image/png", payload: png)
    } else if let tiff = pb.data(forType: .tiff),
              let rep = NSBitmapImageRep(data: tiff),
              let png = rep.representation(using: .png, properties: [:]) {
        pushToWindows(type: "image/png", payload: png)
    }
}
timer.resume()

print("nectar-clipd listening on :\(config.listenPort) -> peer \(config.peerUrl)")
dispatchMain()
