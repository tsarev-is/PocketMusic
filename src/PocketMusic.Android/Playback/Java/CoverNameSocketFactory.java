package com.pocketmusic.playback;

import android.net.ssl.SSLSockets;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.Socket;
import java.net.SocketAddress;
import java.net.SocketException;
import java.security.GeneralSecurityException;
import java.util.Collections;
import javax.net.ssl.HandshakeCompletedListener;
import javax.net.ssl.SNIHostName;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLParameters;
import javax.net.ssl.SSLSession;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;

/**
 * Makes TLS over a connected socket and shows a cover name there. The HTTP client of the platform names the host of the URL through
 * {@link SSLSocket#setSSLParameters}; the sockets of this factory put the cover name in its place and leave everything else to the socket of
 * the platform, whose trust in certificates is the usual one.
 */
final class CoverNameSocketFactory extends SSLSocketFactory {
    private final String cover;
    private final SSLSocketFactory platform;

    CoverNameSocketFactory(String cover) throws IOException {
        this.cover = cover;
        try {
            // A context of its own: TLS sessions are kept by the name shown, and one with another server under the cover name would bring
            // the certificate of that server.
            SSLContext context = SSLContext.getInstance("TLS");
            context.init(null, null, null);
            platform = context.getSocketFactory();
        } catch (GeneralSecurityException e) {
            throw new IOException(e);
        }
    }

    @Override
    public Socket createSocket(Socket socket, String host, int port, boolean autoClose) throws IOException {
        SSLSocket secured = (SSLSocket) platform.createSocket(socket, cover, port, autoClose);
        // The HTTP client turns the tickets of TLS sessions on only for the sockets of the platform itself.
        if (SSLSockets.isSupportedSocket(secured)) {
            SSLSockets.setUseSessionTickets(secured, true);
        }
        return new CoverNameSocket(secured, cover);
    }

    @Override
    public Socket createSocket(String host, int port) throws IOException {
        throw unconnected();
    }

    @Override
    public Socket createSocket(String host, int port, InetAddress localHost, int localPort) throws IOException {
        throw unconnected();
    }

    @Override
    public Socket createSocket(InetAddress host, int port) throws IOException {
        throw unconnected();
    }

    @Override
    public Socket createSocket(InetAddress address, int port, InetAddress localAddress, int localPort) throws IOException {
        throw unconnected();
    }

    private static SocketException unconnected() {
        return new SocketException("The cover name is shown only over a connected socket.");
    }

    @Override
    public String[] getDefaultCipherSuites() {
        return platform.getDefaultCipherSuites();
    }

    @Override
    public String[] getSupportedCipherSuites() {
        return platform.getSupportedCipherSuites();
    }

    private static final class CoverNameSocket extends SSLSocket {
        private final SSLSocket socket;
        private final String cover;

        CoverNameSocket(SSLSocket socket, String cover) {
            this.socket = socket;
            this.cover = cover;
        }

        @Override
        public void setSSLParameters(SSLParameters parameters) {
            parameters.setServerNames(Collections.singletonList(new SNIHostName(cover)));
            socket.setSSLParameters(parameters);
        }

        @Override public SSLParameters getSSLParameters() { return socket.getSSLParameters(); }
        @Override public void startHandshake() throws IOException { socket.startHandshake(); }
        @Override public SSLSession getSession() { return socket.getSession(); }
        @Override public SSLSession getHandshakeSession() { return socket.getHandshakeSession(); }
        @Override public String getApplicationProtocol() { return socket.getApplicationProtocol(); }
        @Override public String getHandshakeApplicationProtocol() { return socket.getHandshakeApplicationProtocol(); }
        @Override public String[] getSupportedCipherSuites() { return socket.getSupportedCipherSuites(); }
        @Override public String[] getEnabledCipherSuites() { return socket.getEnabledCipherSuites(); }
        @Override public void setEnabledCipherSuites(String[] suites) { socket.setEnabledCipherSuites(suites); }
        @Override public String[] getSupportedProtocols() { return socket.getSupportedProtocols(); }
        @Override public String[] getEnabledProtocols() { return socket.getEnabledProtocols(); }
        @Override public void setEnabledProtocols(String[] protocols) { socket.setEnabledProtocols(protocols); }
        @Override public void addHandshakeCompletedListener(HandshakeCompletedListener listener) { socket.addHandshakeCompletedListener(listener); }
        @Override public void removeHandshakeCompletedListener(HandshakeCompletedListener listener) { socket.removeHandshakeCompletedListener(listener); }
        @Override public void setUseClientMode(boolean mode) { socket.setUseClientMode(mode); }
        @Override public boolean getUseClientMode() { return socket.getUseClientMode(); }
        @Override public void setNeedClientAuth(boolean need) { socket.setNeedClientAuth(need); }
        @Override public boolean getNeedClientAuth() { return socket.getNeedClientAuth(); }
        @Override public void setWantClientAuth(boolean want) { socket.setWantClientAuth(want); }
        @Override public boolean getWantClientAuth() { return socket.getWantClientAuth(); }
        @Override public void setEnableSessionCreation(boolean enabled) { socket.setEnableSessionCreation(enabled); }
        @Override public boolean getEnableSessionCreation() { return socket.getEnableSessionCreation(); }

        @Override public InputStream getInputStream() throws IOException { return socket.getInputStream(); }
        @Override public OutputStream getOutputStream() throws IOException { return socket.getOutputStream(); }
        @Override public void close() throws IOException { socket.close(); }
        @Override public void shutdownInput() throws IOException { socket.shutdownInput(); }
        @Override public void shutdownOutput() throws IOException { socket.shutdownOutput(); }
        @Override public boolean isConnected() { return socket.isConnected(); }
        @Override public boolean isBound() { return socket.isBound(); }
        @Override public boolean isClosed() { return socket.isClosed(); }
        @Override public boolean isInputShutdown() { return socket.isInputShutdown(); }
        @Override public boolean isOutputShutdown() { return socket.isOutputShutdown(); }
        @Override public void setSoTimeout(int timeout) throws SocketException { socket.setSoTimeout(timeout); }
        @Override public int getSoTimeout() throws SocketException { return socket.getSoTimeout(); }
        @Override public void setTcpNoDelay(boolean on) throws SocketException { socket.setTcpNoDelay(on); }
        @Override public boolean getTcpNoDelay() throws SocketException { return socket.getTcpNoDelay(); }
        @Override public InetAddress getInetAddress() { return socket.getInetAddress(); }
        @Override public InetAddress getLocalAddress() { return socket.getLocalAddress(); }
        @Override public int getPort() { return socket.getPort(); }
        @Override public int getLocalPort() { return socket.getLocalPort(); }
        @Override public SocketAddress getRemoteSocketAddress() { return socket.getRemoteSocketAddress(); }
        @Override public SocketAddress getLocalSocketAddress() { return socket.getLocalSocketAddress(); }
        @Override public String toString() { return socket.toString(); }
    }
}
