import AppKit
import AVFoundation
import ScreenCaptureKit
import VideoToolbox

struct CaptureError: LocalizedError {
    let errorDescription: String?
    init(_ reason: String) { errorDescription = reason }
}

final class Recorder: NSObject, SCStreamOutput, SCStreamDelegate {
    let writer: AVAssetWriter
    let video: AVAssetWriterInput
    let queue = DispatchQueue(label: "TerraBlind.frames", qos: .userInitiated)
    var start: CMTime?
    var last: CMTime?
    var frames = 0, dropped = 0
    var failure: String?
    let path: String

    init(_ path: String) throws {
        self.path = path
        writer = try AVAssetWriter(outputURL: URL(fileURLWithPath: path + ".mov"), fileType: .mov)
        writer.movieFragmentInterval = CMTime(seconds: 4, preferredTimescale: 600)
        video = AVAssetWriterInput(mediaType: .video, outputSettings: [
            AVVideoCodecKey: AVVideoCodecType.hevc,
            AVVideoWidthKey: 2560, AVVideoHeightKey: 1440,
            AVVideoEncoderSpecificationKey: [kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: true],
            AVVideoCompressionPropertiesKey: [
                AVVideoAverageBitRateKey: 18_000_000, AVVideoExpectedSourceFrameRateKey: 60,
                AVVideoMaxKeyFrameIntervalKey: 120, AVVideoAllowFrameReorderingKey: false
            ]
        ])
        video.expectsMediaDataInRealTime = true
        guard writer.canAdd(video) else { throw CaptureError("Unsupported video track") }
        writer.add(video)
        guard writer.startWriting() else { throw writer.error ?? CaptureError("Cannot open movie") }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        queue.async { self.failure = error.localizedDescription }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer buffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard buffer.isValid, writer.status == .writing else { return }
        let time = buffer.presentationTimeStamp
        guard type == .screen,
              let info = (CMSampleBufferGetSampleAttachmentsArray(buffer, createIfNecessary: false) as? [[SCStreamFrameInfo:Any]])?.first,
              info[.status] as? Int == SCFrameStatus.complete.rawValue else { return }
        guard video.isReadyForMoreMediaData else { dropped += 1; return }
        if start == nil {
            writer.startSession(atSourceTime: time)
            start = time
            print("VIDEO host=\(time.seconds) clock=\(CMClockGetTime(CMClockGetHostTimeClock()).seconds)")
            fflush(stdout)
            do { try String(time.seconds).write(toFile: path + ".sync", atomically: true, encoding: .utf8) }
            catch { failure = error.localizedDescription }
        }
        if video.append(buffer) {
            frames += 1
            last = time
        } else { failure = writer.error?.localizedDescription ?? "Video append failed" }
    }

    func run(_ pid: pid_t) async throws {
        let content = try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
        guard let window = content.windows.filter({ $0.owningApplication?.processID == pid && $0.windowLayer == 0 })
            .max(by: { $0.frame.width * $0.frame.height < $1.frame.width * $1.frame.height }) else {
            throw CaptureError("Game window unavailable")
        }
        let filter = SCContentFilter(desktopIndependentWindow: window)
        print("WINDOW pid=\(pid) id=\(window.windowID) points=\(filter.contentRect) scale=\(filter.pointPixelScale)")
        let config = SCStreamConfiguration()
        config.width = 2560
        config.height = 1440
        config.ignoreShadowsSingleWindow = true
        config.ignoreGlobalClipSingleWindow = true
        config.showsCursor = false
        config.scalesToFit = true
        config.queueDepth = 5
        config.minimumFrameInterval = CMTime(value: 1, timescale: 60)
        config.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        config.colorMatrix = kCVImageBufferYCbCrMatrix_ITU_R_709_2
        config.capturesAudio = false
        let stream = SCStream(filter: filter, configuration: config, delegate: self)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)
        try await stream.startCapture()
        let manager = FileManager.default
        let directory = (path as NSString).deletingLastPathComponent
        var reason = "stop"
        var ticks = 0
        while kill(pid, 0) == 0 && !manager.fileExists(atPath: path + ".stop") {
            try await Task.sleep(nanoseconds: 200_000_000)
            ticks += 1
            let (problem, count) = queue.sync { (failure, frames) }
            if problem != nil || writer.status == .failed { break }
            if ticks > 50 && count == 0 { reason = "No video frames"; break }
            if ticks % 10 == 0, let free = try? manager.attributesOfFileSystem(forPath: directory)[.systemFreeSize] as? NSNumber,
               free.int64Value < 1_500_000_000 { reason = "Low disk space"; break }
        }
        try? await stream.stopCapture()
        queue.sync {
            video.markAsFinished()
        }
        if writer.status == .writing { await writer.finishWriting() }
        print("END frames=\(frames) skipped=\(dropped) seconds=\((last?.seconds ?? 0) - (start?.seconds ?? 0)) reason=\(reason)")
        if let error = writer.error { throw error }
        if let failure { throw CaptureError(failure) }
        if reason != "stop" { throw CaptureError(reason) }
    }
}

@main
struct Capture {
    static func main() async {
        NSApplication.shared.setActivationPolicy(.prohibited)
        do {
            guard CommandLine.arguments.count == 3, let pid = Int32(CommandLine.arguments[1]), pid > 0 else {
                throw CaptureError("Expected PID and output prefix")
            }
            guard CGPreflightScreenCaptureAccess() else { throw CaptureError("Screen capture permission missing") }
            let recorder = try Recorder(CommandLine.arguments[2])
            try await recorder.run(pid)
        } catch {
            print("CAPTURE ERROR \(error)")
            exit(1)
        }
    }
}
