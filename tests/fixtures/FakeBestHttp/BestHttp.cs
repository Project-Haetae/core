using System;

namespace BestHTTP
{
    public enum HTTPMethods { Get, Post }
    public delegate void OnRequestFinishedDelegate(HTTPRequest req, HTTPResponse resp);

    public class HTTPResponse
    {
        public string DataAsText { get { return ""; } }
        public byte[] Data { get { return new byte[0]; } }
        public bool IsSuccess { get { return false; } }
        public int StatusCode { get { return 0; } }
    }

    // Same shape as the real API; it never does anything (tests only compile against it).
    public class HTTPRequest
    {
        public HTTPRequest(Uri uri) { }
        public HTTPRequest(Uri uri, HTTPMethods method, OnRequestFinishedDelegate callback) { }
        public void AddField(string name, string value) { }
        public HTTPRequest Send() { throw new InvalidOperationException("the fake BestHTTP must never run"); }
    }
}
