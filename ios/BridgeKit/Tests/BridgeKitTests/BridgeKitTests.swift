import CryptoKit
import Foundation
import XCTest
@testable import BridgeKit

final class PairingCryptoTests: XCTestCase {
    private let secret = Data((0..<16).map { UInt8($0) })
    private let fpA = String(repeating: "a", count: 64)
    private let fpB = String(repeating: "b", count: 64)

    /// Same vectors as windows/tests/Bridge.Core.Tests/PairingTests.cs and tools/fakephone.
    func testMatchesCrossLanguageVectors() {
        XCTAssertEqual(PairingCrypto.clientProof(secret: secret, phoneFingerprint: fpA, pcFingerprint: fpB),
                       "xikdRK2AHhPLDV2jeWqVdsKapD3G_LW-nz9pa5PMRxU")
        XCTAssertEqual(PairingCrypto.serverProof(secret: secret, phoneFingerprint: fpA, pcFingerprint: fpB),
                       "LMruAv2GvOXdWh6sTP8caFO1neOAB8KcaDTTPhrL-TE")
        XCTAssertEqual(PairingCrypto.confirmationCode(fpA, fpB), "478527")
    }

    func testConfirmationCodeIgnoresOrder() {
        let a = DeviceIdentity().fingerprint, b = DeviceIdentity().fingerprint
        XCTAssertEqual(PairingCrypto.confirmationCode(a, b), PairingCrypto.confirmationCode(b, a))
        XCTAssertEqual(PairingCrypto.confirmationCode(a, b).count, 6)
    }

    func testProofsMatchIsExact() {
        let proof = PairingCrypto.clientProof(secret: secret, phoneFingerprint: fpA, pcFingerprint: fpB)
        XCTAssertTrue(PairingCrypto.proofsMatch(proof, proof))
        XCTAssertFalse(PairingCrypto.proofsMatch(proof, String(proof.dropLast()) + "A"))
        XCTAssertFalse(PairingCrypto.proofsMatch(proof, String(proof.dropLast())))
    }

    func testBase64URL() {
        XCTAssertEqual(Base64URL.encode(Data([251, 255, 0, 1])), "-_8AAQ")
        XCTAssertEqual(Base64URL.decode("-_8AAQ"), Data([251, 255, 0, 1]))
        let random = Data((0..<33).map { _ in UInt8.random(in: 0...255) })
        XCTAssertEqual(Base64URL.decode(Base64URL.encode(random)), random)
    }
}

final class PairingLinkTests: XCTestCase {
    /// A link exactly as Bridge.Core.Pairing.PairingLink.Create writes it (C# property order, no spaces).
    func testParsesTheWindowsLink() throws {
        let json = #"{"v":1,"id":"cbe806a2da124298970519b569bb13ee","name":"DESKTOP-I4H62GK","fp":"\#(String(repeating: "c", count: 64))","addrs":["192.168.1.20","100.70.38.58"],"port":47820,"secret":"S8YGy9LI2bEuXmwtoquZqQ","exp":1796787911187}"#
        let link = PairingLink.prefix + Base64URL.encode(Data(json.utf8))
        let payload = try PairingLink.parse(link)
        XCTAssertEqual(payload.deviceId, "cbe806a2da124298970519b569bb13ee")
        XCTAssertEqual(payload.name, "DESKTOP-I4H62GK")
        XCTAssertEqual(payload.addresses, ["192.168.1.20", "100.70.38.58"])
        XCTAssertEqual(payload.port, 47820)
        XCTAssertEqual(payload.secretBytes?.count, 16)
        XCTAssertEqual(payload.expiresAtMs, 1_796_787_911_187)
    }

    func testRejectsOtherText() {
        XCTAssertThrowsError(try PairingLink.parse("https://example.com"))
        XCTAssertThrowsError(try PairingLink.parse("bridge://pair?d=!!!"))
    }

    func testRoundTrips() throws {
        let payload = QRPayload(v: 1, deviceId: "pc", name: "Desk", fingerprint: String(repeating: "d", count: 64),
                                addresses: ["10.0.0.2"], port: 47820, secret: Base64URL.encode(Data(count: 16)), expiresAtMs: 1)
        XCTAssertEqual(try PairingLink.parse(PairingLink.make(payload)), payload)
    }
}

final class EnvelopeTests: XCTestCase {
    /// A frame as Bridge.Net sends it.
    func testParsesAWindowsFrame() throws {
        let frame = #"{"v":1,"id":"01JF3K9QZ8ABCDEFGHJKMNPQRS","type":"hello","from":"pc","ts":1765247400000,"body":{"name":"DESKTOP","platform":"windows","appVersion":"0.1.0","capabilities":["clip.text","clip.image","files","url"]}}"#
        let envelope = try Envelope.parse(frame)
        XCTAssertEqual(envelope.type, MessageType.hello)
        XCTAssertEqual(envelope.ts, 1_765_247_400_000)
        let hello = try envelope.decodeBody(HelloBody.self)
        XCTAssertEqual(hello.platform, .windows)
        XCTAssertEqual(hello.capabilities.count, 4)
    }

    func testNumbersAndBooleansSurviveARoundTrip() throws {
        let frame = #"{"v":1,"id":"X","type":"file.done","from":"pc","ts":5,"body":{"offerId":"O","results":[{"name":"a","ok":true},{"name":"b","ok":false,"error":"checksum_mismatch"}]}}"#
        let again = try Envelope.parse(try Envelope.parse(frame).serialized())
        let done = try again.decodeBody(FileDoneBody.self)
        XCTAssertEqual(done.results.map(\.ok), [true, false])
        XCTAssertEqual(done.results[1].error, "checksum_mismatch")
    }

    func testSerializesCamelCaseAndOmitsNil() throws {
        let envelope = try Envelope(type: MessageType.clipPush, from: "phone", body: ClipFactory.text("hello"))
        let json = try envelope.serialized()
        XCTAssertTrue(json.contains(#""kind":"text""#))
        XCTAssertTrue(json.contains(#""sha256":"2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824""#))
        XCTAssertFalse(json.contains("blobRef"))
        XCTAssertFalse(json.contains("\\/"))
    }

    func testRejectsBadFrames() {
        XCTAssertThrowsError(try Envelope.parse("not json")) { XCTAssertEqual($0 as? ProtocolError, .invalidJSON) }
        XCTAssertThrowsError(try Envelope.parse(#"{"v":2,"id":"x","type":"ping","from":"d","ts":1,"body":{}}"#)) {
            XCTAssertEqual($0 as? ProtocolError, .unsupportedVersion(2))
        }
        XCTAssertThrowsError(try Envelope.parse(#"{"v":1,"id":"x","from":"d","ts":1,"body":{}}"#)) {
            XCTAssertEqual($0 as? ProtocolError, .missingField("type"))
        }
    }
}

final class ULIDTests: XCTestCase {
    func testFormatAndUniqueness() {
        let ids = (0..<1000).map { _ in ULID.make() }
        XCTAssertTrue(ids.allSatisfy(ULID.isValid))
        XCTAssertEqual(Set(ids).count, 1000)
    }

    func testSortsByTime() {
        let earlier = ULID.make(date: Date(timeIntervalSince1970: 1_700_000_000))
        let later = ULID.make(date: Date(timeIntervalSince1970: 1_700_000_001))
        XCTAssertLessThan(earlier, later)
    }

    func testKnownEncoding() {
        XCTAssertEqual(ULID.encode([UInt8](repeating: 0, count: 16)), String(repeating: "0", count: 26))
        XCTAssertEqual(ULID.encode([UInt8](repeating: 0xFF, count: 16)), "7" + String(repeating: "Z", count: 25))
    }
}

final class ClipFactoryTests: XCTestCase {
    func testDetectsURLs() {
        XCTAssertEqual(ClipFactory.text("https://example.com/a?b=c").kind, .url)
        XCTAssertEqual(ClipFactory.text("  http://localhost:8080  ").kind, .url)
        XCTAssertEqual(ClipFactory.text("example.com").kind, .text)
        XCTAssertEqual(ClipFactory.text("ftp://example.com").kind, .text)
        XCTAssertEqual(ClipFactory.text("just words").kind, .text)
    }

    func testImagesInlineOrBlob() throws {
        let small = try ClipFactory.image(Data(count: 1000), mime: "image/png")
        XCTAssertNotNil(small.data)
        XCTAssertNil(small.blobRef)
        let big = Data(count: ClipLimits.inlineImageBytes + 1)
        XCTAssertThrowsError(try ClipFactory.image(big, mime: "image/png")) { XCTAssertEqual($0 as? ClipError, .needsBlob) }
        XCTAssertEqual(try ClipFactory.image(big, mime: "image/png", blobRef: "clip/X").blobRef, "clip/X")
    }

    func testVerify() {
        let clip = ClipFactory.text("hello")
        XCTAssertTrue(ClipFactory.verify(clip))
        var tampered = clip
        tampered.text = "hellO"
        XCTAssertFalse(ClipFactory.verify(tampered))
    }
}

final class IdentityTests: XCTestCase {
    func testFingerprintIsSHA256OfSPKI() {
        let identity = DeviceIdentity()
        XCTAssertEqual(identity.fingerprint.count, 64)
        XCTAssertEqual(identity.fingerprint, ClipFactory.sha256Hex(identity.subjectPublicKeyInfo))
    }

    func testCertificateSignatureVerifies() throws {
        let identity = DeviceIdentity()
        let der = Array(try identity.selfSignedCertificate())
        // Outer SEQUENCE -> first element is the TBS SEQUENCE; the signature BIT STRING is last.
        let (tbs, afterTBS) = try readTLV(der, at: headerLength(der, at: 0))
        let (_, afterAlg) = try readTLV(der, at: afterTBS)
        let (bitString, _) = try readTLV(der, at: afterAlg)
        let signatureDER = Data(bitString.dropFirst(headerLength(bitString, at: 0) + 1))
        let signature = try P256.Signing.ECDSASignature(derRepresentation: signatureDER)
        XCTAssertTrue(identity.privateKey.publicKey.isValidSignature(signature, for: Data(tbs)))
    }

    #if canImport(Security)
    func testSecurityFrameworkAcceptsTheCertificate() throws {
        let identity = DeviceIdentity()
        let der = try identity.selfSignedCertificate()
        let certificate = try XCTUnwrap(SecCertificateCreateWithData(nil, der as CFData))
        let key = try XCTUnwrap(SecCertificateCopyKey(certificate))
        let external = try XCTUnwrap(SecKeyCopyExternalRepresentation(key, nil) as Data?)
        XCTAssertEqual(external, identity.privateKey.publicKey.x963Representation)
    }
    #endif

    func testOidAndTimeEncoding() {
        XCTAssertEqual(DER.objectIdentifier("1.2.840.10045.4.3.2"), [0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x04, 0x03, 0x02])
        XCTAssertEqual(DER.integer(2), [0x02, 0x01, 0x02])
        XCTAssertEqual(DER.integer([0x80]), [0x02, 0x02, 0x00, 0x80])
        XCTAssertEqual(DER.length(300), [0x82, 0x01, 0x2C])
        let date = Date(timeIntervalSince1970: 1_765_247_400) // 2025-12-09 02:30:00 UTC
        XCTAssertEqual(DER.time(date), [0x17, 0x0D] + Array("251209023000Z".utf8))
    }

    // Small DER reader for the test only.
    private func headerLength(_ bytes: [UInt8], at index: Int) -> Int {
        let first = bytes[index + 1]
        return first < 0x80 ? 2 : 2 + Int(first & 0x7F)
    }

    private func readTLV(_ bytes: [UInt8], at index: Int) throws -> (element: [UInt8], next: Int) {
        let first = bytes[index + 1]
        var length = 0
        var header = 2
        if first < 0x80 {
            length = Int(first)
        } else {
            let count = Int(first & 0x7F)
            for i in 0..<count { length = length << 8 | Int(bytes[index + 2 + i]) }
            header += count
        }
        let end = index + header + length
        guard end <= bytes.count else { throw ProtocolError.invalidJSON }
        return (Array(bytes[index..<end]), end)
    }
}
