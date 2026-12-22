namespace Shiny.UniversalHubs.Protocol;

/// <summary>
/// The kind of logical message a frame belongs to. Values are part of the wire protocol - never renumber.
/// </summary>
public enum FrameKind : byte
{
    // client -> host
    Handshake = 0x01,
    Invoke = 0x10,
    StreamInvoke = 0x12,
    Cancel = 0x13,
    Rename = 0x14,
    Resume = 0x15,          // a dropped client back on a new link, payload = ResumeInfo; answered with a HandshakeAck
    Ping = 0x16,            // a latency probe, empty; answered with a Pong of the same id - only to a host whose HandshakeAck says Ping
    ResumeProof = 0x19,     // the client's signature over a ResumeChallenge; answered with a HandshakeAck
    ClientCallResult = 0x17,// the answer to a ClientCall, id = the call's, payload = the result (empty for Task)
    ClientCallError = 0x18, // the client's handler failed, id = the call's, payload = RemoteError
    TracedInvoke = 0x1A,    // an Invoke with the caller's trace first in its payload (trace id 16, span id 8, flags 1) - only to a host whose HandshakeAck says Traces
    TracedStreamInvoke = 0x1B, // a StreamInvoke with the caller's trace first, as TracedInvoke
    // Disconnect (0x40) is also sent client -> host when the client leaves

    // host -> client
    HandshakeAck = 0x02,
    ResumeChallenge = 0x03, // instead of a HandshakeAck to a Resume: what to sign - only for a client whose handshake had a ResumeKey
    Completion = 0x21,
    StreamItem = 0x22,
    StreamEnd = 0x23,
    Error = 0x24,
    Push = 0x30,
    HostRenamed = 0x31,
    ClientCall = 0x32,      // the host calls a client handler, name = the call, payload = arguments - only to a client whose handshake says ClientCalls
    ClientCallCancel = 0x33,// the host stopped waiting for a ClientCall, id = the call's
    Pong = 0x25,            // the answer to a Ping, empty
    Disconnect = 0x40,

    // both ways: files, media and streams of the contract, payload = LaneFrame - only to a host whose HandshakeAck says Lanes
    Lane = 0x50,

    // both ways: a message of the peer link, which paired devices talk over whatever the transport - nothing else goes over such a link
    Peer = 0x51
}
