package native

import "fmt"

// Only static operation names and numeric OS status are exported. No provider
// exception text, usernames, paths, request bytes or secrets are disclosed.
type Failure struct {
	Stage string
	Code  uint32
}

func (f Failure) Error() string { return fmt.Sprintf("%s: 0x%08x", f.Stage, f.Code) }
func PublicFailure(err error) string {
	if f, ok := err.(Failure); ok {
		return f.Error()
	}
	return "TPM_NATIVE_UNAVAILABLE"
}
