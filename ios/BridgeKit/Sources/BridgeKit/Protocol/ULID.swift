import Foundation

/// ULID: 48-bit millisecond timestamp + 80 random bits, Crockford base32, 26 characters.
public enum ULID {
    private static let alphabet = Array("0123456789ABCDEFGHJKMNPQRSTVWXYZ")

    public static func make(date: Date = Date()) -> String {
        var bytes = [UInt8](repeating: 0, count: 16)
        var ms = UInt64(max(0, date.timeIntervalSince1970 * 1000))
        for i in stride(from: 5, through: 0, by: -1) {
            bytes[i] = UInt8(ms & 0xFF)
            ms >>= 8
        }
        var generator = SystemRandomNumberGenerator()
        for i in 6..<16 { bytes[i] = UInt8.random(in: .min ... .max, using: &generator) }
        return encode(bytes)
    }

    /// 128 bits as 26 base32 characters; the first character carries the top 3 bits.
    static func encode(_ bytes: [UInt8]) -> String {
        precondition(bytes.count == 16)
        var chars = [Character](repeating: "0", count: 26)
        // Process as a 130-bit big number, 5 bits at a time from the right.
        var value = bytes
        for index in stride(from: 25, through: 0, by: -1) {
            var remainder = 0
            for i in 0..<value.count {
                let current = remainder * 256 + Int(value[i])
                value[i] = UInt8(current / 32)
                remainder = current % 32
            }
            chars[index] = alphabet[remainder]
        }
        return String(chars)
    }

    public static func isValid(_ text: String) -> Bool {
        text.count == 26 && text.allSatisfy { alphabet.contains($0) }
    }
}
