//go:build tpmtest

// Development-only transport adapter. Excluded from the production helper.
// Caller must create and own this disposable loopback swtpm instance.
package main

import (
	"bufio"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"time"

	"github.com/google/go-tpm/tpm2"
	"walletvault.local/tpm-helper/internal/gate"
)

type request struct {
	Operation     string `json:"operation"`
	Key           []byte `json:"key"`
	Authorization []byte `json:"authorization"`
	Blob          []byte `json:"blob"`
}
type rawTPM struct{ connection net.Conn }

func (t rawTPM) Send(data []byte) ([]byte, error) {
	if _, err := t.connection.Write(data); err != nil {
		return nil, err
	}
	header := make([]byte, 10)
	if _, err := io.ReadFull(t.connection, header); err != nil {
		return nil, err
	}
	length := binary.BigEndian.Uint32(header[2:6])
	if length < 10 || length > 4096 {
		return nil, errors.New("lab response length")
	}
	result := make([]byte, length)
	copy(result, header)
	_, err := io.ReadFull(t.connection, result[10:])
	return result, err
}
func run() error {
	if len(os.Args) < 2 || len(os.Args) > 3 {
		return errors.New("owned loopback address required")
	}
	host, _, err := net.SplitHostPort(os.Args[1])
	if err != nil || host != "127.0.0.1" {
		return errors.New("loopback only")
	}
	connection, err := net.DialTimeout("tcp", os.Args[1], 5*time.Second)
	if err != nil {
		return err
	}
	defer connection.Close()
	connection.SetDeadline(time.Now().Add(5 * time.Minute))
	tpm := rawTPM{connection}
	_, err = (tpm2.Startup{StartupType: tpm2.TPMSUClear}).Execute(tpm)
	if err != nil && !errors.Is(err, tpm2.TPMRCInitialize) {
		return err
	}
	primary, err := (tpm2.CreatePrimary{PrimaryHandle: tpm2.TPMRHOwner, InPublic: tpm2.New2B(tpm2.RSASRKTemplate)}).Execute(tpm)
	if err != nil {
		return err
	}
	defer (tpm2.FlushContext{FlushHandle: primary.ObjectHandle}).Execute(tpm)
	p := gate.Parent{TPM: tpm, Handle: primary.ObjectHandle, Namespace: "12345678-1234-4234-8234-123456789abc"}
	if len(os.Args) == 3 && os.Args[2] == "--selftest" {
		r := gate.Qualify(p)
		json.NewEncoder(os.Stdout).Encode(r)
		if !r.Passed {
			return errors.New(r.Error)
		}
		return nil
	}
	input := bufio.NewScanner(os.Stdin)
	input.Buffer(make([]byte, 1024), gate.MaxPacket)
	for count := 0; input.Scan(); count++ {
		if count >= 32 {
			return errors.New("lab request limit")
		}
		var req request
		if gate.DecodeStrict(input.Bytes(), &req) != nil {
			return errors.New("invalid lab request")
		}
		response := map[string]any{"ok": false}
		var result []byte
		switch req.Operation {
		case "seal":
			result, err = p.Seal(req.Key, req.Authorization)
			if err == nil {
				response["blob"] = result
			}
		case "unseal":
			result, err = p.Unseal(req.Blob, req.Authorization)
			if err == nil {
				response["key"] = result
			}
		default:
			return errors.New("invalid lab operation")
		}
		gate.Wipe(req.Key)
		gate.Wipe(req.Authorization)
		if err == nil {
			response["ok"] = true
		} else {
			response["error"] = gate.SafeError(err)
		}
		if err = json.NewEncoder(os.Stdout).Encode(response); err != nil {
			return err
		}
		gate.Wipe(result)
	}
	return input.Err()
}
func main() {
	if err := run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
