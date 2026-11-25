package main

import (
	"bufio"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"strconv"
	"strings"
	"time"
)

const (
	serverKey = "Tor safe cookie authentication server-to-controller hash"
	clientKey = "Tor safe cookie authentication controller-to-server hash"
)

func cookieHash(key string, values ...[]byte) []byte {
	mac := hmac.New(sha256.New, []byte(key))
	for _, value := range values {
		mac.Write(value)
	}
	return mac.Sum(nil)
}

func controlLine(reader *bufio.Reader, prefix string) (string, error) {
	line, err := reader.ReadSlice('\n')
	if err != nil {
		return "", err
	}
	reply := string(line)
	if !strings.HasPrefix(reply, prefix) || !strings.HasSuffix(reply, "\r\n") {
		return "", errors.New("unexpected Tor control response")
	}
	return strings.TrimSuffix(strings.TrimPrefix(reply, prefix), "\r\n"), nil
}

func authenticate(conn net.Conn, reader *bufio.Reader, cookie []byte) error {
	var nonce [32]byte
	if _, err := rand.Read(nonce[:]); err != nil {
		return err
	}
	if _, err := fmt.Fprintf(conn, "AUTHCHALLENGE SAFECOOKIE %x\r\n", nonce); err != nil {
		return err
	}
	reply, err := controlLine(reader, "250 AUTHCHALLENGE ")
	fields := strings.Fields(reply)
	if err != nil || len(fields) != 2 || !strings.HasPrefix(fields[0], "SERVERHASH=") ||
		!strings.HasPrefix(fields[1], "SERVERNONCE=") {
		return errors.New("invalid Tor authentication challenge")
	}
	serverHash, hashErr := hex.DecodeString(strings.TrimPrefix(fields[0], "SERVERHASH="))
	serverNonce, nonceErr := hex.DecodeString(strings.TrimPrefix(fields[1], "SERVERNONCE="))
	if hashErr != nil || nonceErr != nil || len(serverNonce) != 32 ||
		!hmac.Equal(serverHash, cookieHash(serverKey, cookie, nonce[:], serverNonce)) {
		return errors.New("Tor server authentication failed")
	}
	if _, err := fmt.Fprintf(conn, "AUTHENTICATE %x\r\n", cookieHash(clientKey, cookie, nonce[:], serverNonce)); err != nil {
		return err
	}
	_, err = controlLine(reader, "250 OK")
	return err
}

func bootstrapProgress(socket, cookiePath string) *int {
	cookie, err := os.ReadFile(cookiePath)
	if err != nil || len(cookie) != 32 {
		return nil
	}
	conn, err := net.DialTimeout("unix", socket, time.Second)
	if err != nil {
		return nil
	}
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(2 * time.Second))
	reader := bufio.NewReaderSize(conn, 4096)
	if err := authenticate(conn, reader, cookie); err != nil {
		return nil
	}
	if _, err := io.WriteString(conn, "GETINFO status/bootstrap-phase\r\n"); err != nil {
		return nil
	}
	reply, err := controlLine(reader, "250-status/bootstrap-phase=")
	if err != nil {
		return nil
	}
	if _, err := controlLine(reader, "250 OK"); err != nil {
		return nil
	}
	for _, field := range strings.Fields(reply) {
		if digits, ok := strings.CutPrefix(field, "PROGRESS="); ok {
			value, err := strconv.Atoi(digits)
			if err == nil && value >= 0 && value <= 100 {
				return &value
			}
		}
	}
	return nil
}

func dialOnion(socks, onion string) (net.Conn, error) {
	conn, err := net.DialTimeout("tcp4", socks, 3*time.Second)
	if err != nil {
		return nil, err
	}
	if err := socksHandshake(conn, onion); err != nil {
		conn.Close()
		return nil, err
	}
	return conn, nil
}

func socksHandshake(conn net.Conn, onion string) error {
	_ = conn.SetDeadline(time.Now().Add(130 * time.Second))
	if _, err := conn.Write([]byte{5, 1, 0}); err != nil {
		return err
	}
	var header [4]byte
	if _, err := io.ReadFull(conn, header[:2]); err != nil {
		return err
	}
	if header[0] != 5 || header[1] != 0 {
		return errors.New("Tor refused the SOCKS greeting")
	}
	request := append([]byte{5, 1, 0, 3, byte(len(onion))}, onion...)
	request = append(request, 0, 80)
	if _, err := conn.Write(request); err != nil {
		return err
	}
	if _, err := io.ReadFull(conn, header[:]); err != nil {
		return err
	}
	if header[0] != 5 || header[1] != 0 || header[2] != 0 {
		return errors.New("Tor refused the onion connection")
	}
	var length int
	switch header[3] {
	case 1:
		length = 4
	case 4:
		length = 16
	case 3:
		if _, err := io.ReadFull(conn, header[:1]); err != nil {
			return err
		}
		length = int(header[0])
	default:
		return errors.New("Tor returned an invalid SOCKS address")
	}
	_, err := io.CopyN(io.Discard, conn, int64(length+2))
	return err
}
