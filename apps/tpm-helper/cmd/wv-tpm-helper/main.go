// One operation over inherited private pipes. No secret command-line arguments,
// files, HTTP endpoints, environment-selected TPMs or software fallback.
package main

import (
	"encoding/json"
	"io"
	"os"
	"runtime"
	"walletvault.local/tpm-helper/internal/gate"
	"walletvault.local/tpm-helper/internal/native"
)

type request struct {
	Operation     string `json:"operation"`
	Namespace     string `json:"namespace"`
	Key           []byte `json:"key,omitempty"`
	Authorization []byte `json:"authorization"`
	Blob          []byte `json:"blob,omitempty"`
}
type response struct {
	OK    bool   `json:"ok"`
	Error string `json:"error,omitempty"`
	Key   []byte `json:"key,omitempty"`
	Blob  []byte `json:"blob,omitempty"`
}

func run() int {
	result := response{}
	defer func() { json.NewEncoder(os.Stdout).Encode(result); gate.Wipe(result.Key) }()
	if native.Harden() != nil {
		result.Error = "TPM_PROCESS_HARDENING_FAILED"
		return 1
	}
	if len(os.Args) != 1 {
		result.Error = "TPM_INVALID_REQUEST"
		return 1
	}
	data, err := io.ReadAll(io.LimitReader(os.Stdin, gate.MaxPacket+1))
	defer gate.Wipe(data)
	var req request
	if err != nil || gate.DecodeStrict(data, &req) != nil || !gate.NamespaceOK(req.Namespace) || len(req.Authorization) != 8 || req.Authorization[0] >= 16 {
		result.Error = "TPM_INVALID_REQUEST"
		return 1
	}
	defer gate.Wipe(req.Key)
	defer gate.Wipe(req.Authorization)
	sealing := req.Operation == "seal_verified"
	reading := req.Operation == "unseal" || req.Operation == "check_binding"
	if (!sealing && !reading && req.Operation != "preflight") ||
		sealing && (len(req.Key) != 32 || len(req.Blob) != 0) ||
		reading && (len(req.Key) != 0 || len(req.Blob) > 8192 || len(req.Blob) == 0) {
		result.Error = "TPM_INVALID_REQUEST"
		return 1
	}
	ecc := !reading
	if reading {
		blob, parseErr := gate.ParseBlob(req.Blob, req.Namespace)
		if parseErr != nil {
			result.Error = gate.SafeError(parseErr)
			return 1
		}
		ecc = blob.Protocol == gate.EccProtocol
	}
	if req.Operation == "preflight" && (len(req.Key) != 0 || len(req.Blob) != 0) {
		result.Error = "TPM_INVALID_REQUEST"
		return 1
	}
	p, err := native.OpenParent(req.Namespace, sealing || req.Operation == "preflight", ecc)
	if err != nil {
		result.Error = "TPM_NATIVE_NOT_AVAILABLE"
		if failure, ok := err.(native.Failure); ok && failure.Stage == "open_storage_parent" && (failure.Code == 0x80090016 || failure.Code == 0x80090011) {
			result.Error = "TPM_RECORD_BINDING_MISMATCH"
		}
		return 1
	}
	defer p.Close()
	if req.Operation == "preflight" {
		if p.DestroyCreated == nil {
			result.Error = "TPM_PREFLIGHT_PARENT_NOT_NEW"
			return 1
		}
		checked := gate.Preflight(*p)
		cleanupErr := p.DestroyCreated()
		if cleanupErr != nil {
			result.Error = "TPM_PREFLIGHT_CLEANUP_FAILED"
			return 1
		}
		if !checked.Passed {
			result.Error = checked.Error
			return 1
		}
		result.OK = true
		return 0
	}
	if req.Operation == "check_binding" {
		err = p.CheckBinding(req.Blob)
	} else if req.Operation == "seal_verified" {
		result.Blob, err = p.SealVerified(req.Key, req.Authorization)
	} else {
		result.Key, err = p.Unseal(req.Blob, req.Authorization)
	}
	if err != nil {
		result.Error = gate.SafeError(err)
		return 1
	}
	result.OK = true
	return 0
}
func main() {
	if len(os.Args) == 2 && (os.Args[1] == "--qualify" || os.Args[1] == "--cleanup-check") {
		r := gate.Qualification{Protocol: "WalletVault/TPMQualification/1", NativeWindows: runtime.GOOS == "windows"}
		namespace, err := gate.NewNamespace()
		if hardenErr := native.Harden(); hardenErr != nil {
			r.Error = "TPM_PROCESS_HARDENING_FAILED"
			json.NewEncoder(os.Stdout).Encode(r)
			os.Exit(1)
		}
		if err != nil {
			r.Error = "RANDOM_FAILED"
		} else {
			p, openErr := native.OpenParent(namespace, true, true)
			if openErr != nil {
				r.Error = native.PublicFailure(openErr)
			} else if p.DestroyCreated == nil {
				p.Close()
				r.Error = "TPM_SELF_TEST_PARENT_NOT_NEW"
			} else {
				if os.Args[1] == "--cleanup-check" {
					r.Passed = true
					r.Before, _ = gate.ReadDA(p.TPM)
				} else {
					r = gate.Qualify(*p)
				}
				r.NativeWindows = runtime.GOOS == "windows"
				if cleanupErr := p.DestroyCreated(); cleanupErr != nil {
					r.Passed = false
					r.Error = "TPM_SELF_TEST_CLEANUP_FAILED"
					r.CleanupError = native.PublicFailure(cleanupErr)
				} else {
					r.CreatedParentDeleted = true
				}
				p.Close()
			}
		}
		json.NewEncoder(os.Stdout).Encode(r)
		if !r.Passed {
			os.Exit(1)
		}
		return
	}
	os.Exit(run())
}
