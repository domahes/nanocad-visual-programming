# Third-party dependency: Open CASCADE Technology

This repository's optional native bridge dynamically links against a
user-supplied, compatible shared build of Open CASCADE Technology (OCCT), and
does not include the OCCT SDK, source, or runtime in the repository.

Open CASCADE Technology is copyrighted by Open CASCADE SAS and contributors.
OCCT 7.8.1 is made available under the GNU Lesser General Public License,
version 2.1, with the special exception described by OCCT's
`OCCT_LGPL_EXCEPTION.txt`, or under separately licensed commercial terms.
Use the license terms of the **exact** OCCT release/build being redistributed.

Official reference materials for the tested release:

- [OCCT 7.8.1 source and release](https://github.com/Open-Cascade-SAS/OCCT/tree/V7_8_1)
- [LICENSE_LGPL_21.txt](https://github.com/Open-Cascade-SAS/OCCT/blob/V7_8_1/LICENSE_LGPL_21.txt)
- [OCCT_LGPL_EXCEPTION.txt](https://github.com/Open-Cascade-SAS/OCCT/blob/V7_8_1/OCCT_LGPL_EXCEPTION.txt)

For redistribution of a binary native package:

- Include the actual LGPL text, special exception, copyright notices and
  third-party dependency notices for the matching binaries in the archive,
  not merely this link list.
- Keep OCCT and the bridge dynamically linked and replaceable with compatible
  builds; do not restrict the recipient's LGPL modification/debugging rights.
- Fulfil the corresponding-source availability duties for redistributed LGPL
  components (including modifications if any). Keep exact build/source
  provenance and follow the applicable license terms for the other runtime
  dependencies.
- Verify the complete dependency list, DLL architecture/version, hashes,
  packaging notices, license obligations and replacement instructions before
  distributing a native release.

This notice is not a substitute for the original license texts or a commercial
license agreement. No Windows distribution package is asserted to have passed
that review by this source-only spike.
