package native

import "errors"

// Delete using a newly opened named-key handle, as required by NCryptDeleteKey.
// The original create handle is released first. Ownership is established by
// this invocation's successful creation, never by enumerating key names.
func cleanupCreated(created bool, original uintptr, reopen func() (uintptr, error), deleteNamed func(uintptr) error, release func(uintptr)) error {
	if !created || original == 0 {
		return errors.New("unowned parent cleanup rejected")
	}
	release(original)
	handle, err := reopen()
	if err != nil {
		return err
	}
	if err = deleteNamed(handle); err != nil {
		release(handle)
		return err
	}
	// NCryptDeleteKey frees the handle on success. Never free it twice.
	return nil
}
