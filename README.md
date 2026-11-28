# TDU1 → TDU2 Car Converter

A WPF-based tool (.NET 9, Dark Mode) that converts vehicles from **Test Drive Unlimited 1** into vehicles compatible with **Test Drive Unlimited 2**.

The converted vehicle replaces an existing TDU2 vehicle (the *donor vehicle*), following the same approach commonly used by TDU2 vehicle mods.


<p align="center">
  <img src="./Screenshots/mainpage.PNG" width="49%" alt=""/>
  <img src="./Screenshots/donatorselect.PNG" width="49%" alt=""/>
</p>

## Workflow

### 1. Select a TDU1 Vehicle

Select your TDU1 game directory (either the main game folder or `Euro\Bnk`) and choose a vehicle.

The tool automatically searches for all associated assets and displays them in a checklist:

- ✔ Found
- ◐ Partially found
- ✖ Missing

The checklist covers:
- Body LODs, lights (`LGT_*`), flares (`FA_*`), wheels (FORK/DISC/D_RIM/D_TIRE), doors and exhausts
- Paint, glass, materials and textures
- Interior components
- Engine sounds
- HUD instruments

A 3D preview is also available (left mouse button to rotate, mouse wheel to zoom).

### 2. Select a TDU2 Donor Vehicle

Select your unpacked TDU2 directory (the one containing `Euro\Bnk`) and choose the vehicle you want to replace.

The tool loads the donor vehicle's banks and uses them to learn its shader templates.

Material mapping from **TDU1 materials → TDU2 shader templates** is performed automatically (very Experimental). You can also override the mapping for individual materials using a dropdown menu.

### 3. Choose an Output Directory

Select the destination directory and start the conversion by clicking **Convert**.

The tool generates the following files:

```text
<Output>\Euro\Bnk\vehicules\high\<donor>.bnk           Body + Textures
<Output>\Euro\Bnk\vehicules\interiors\<donor>_i.bnk    Interior
<Output>\Euro\Bnk\vehicules\med\<donor>_med.bnk        Medium LOD
<Output>\Euro\Bnk\sound\vehicles\<donor>_high.bnk      Engine Sound
<Output>\Euro\Bnk\frontend\<res>\gauges\<donor>.bnk    HUD Instruments
<Output>\report_<vehicle>_to_<donor>.txt               Report + Full Log
```

Copy the generated `Euro` directory into your TDU2 installation directory.

**Always back up your original files before replacing them!**

At the bottom of the window, an log displays the current conversion progress. Errors are highlighted in red and warnings in orange.

A progress bar and estimated remaining time are displayed below the log.

## Conversion Details

| Component | Conversion Method |
|---|---|
| **Geometry `.3dg`** | Converts TDU1 PRIM/DLST (planar streams, packed normals, u16/u32 indices, strips/lists/fans) into TDU2 v3.4 PRIM/DXVB/DXIB (layouts `0x0140` and `0x1040`, half-float normals/tangents, single triangle strips). The vertex layout is determined individually for each material using the corresponding donor mesh as a template. Missing tangents/normals are generated automatically. Meshes with more than 65,535 vertices are split into smaller sections. |
| **Scene `.3dd`** | MBNK/OBJ./INS./HIE. structures are carried over (their formats are almost identical between both games). REAL data is regenerated. Missing donor nodes (`EXO_FX`, `DVRSEAT_HR`, `HAND_HR_*`, doors, etc.) can optionally be added as empty pivots. |
| **Materials `.2dm`** | The donor vehicle's complete TDU2 MAT. record is used as a template (shader GUID, specular settings and parameters). The converter transfers the material name, render states (12 bytes, identical in both games), colors and textures for each slot. Texture slots are determined by the sampler registers of the donor template. |
| **Textures `.2db`** | DXT1/3/5 and ARGB textures are copied directly (only the headers differ between the formats). 16-bit and grayscale formats are converted to ARGB8. Smaller mip levels are padded with complete 4×4 blocks. Optionally, unique texture names can be generated. |
| **Lights** | `LGT_*` objects are converted into regular vehicle parts using donor light templates. `FA_*` flares are converted into TDU2 billboards (layout `0x0840`), provided the donor vehicle contains flare definitions. |
| **Sound** | **Mode 1 (recommended):** Volume and pitch curves are taken from the donor vehicle, while the actual audio samples come from TDU1 (mapped using `sSampleName`/`SampleID`). **Mode 2:** Uses the complete TDU1 `CarVSTConfig.xmb`, with `nCarID` replaced by the donor vehicle's ID. PCM audio is encoded into MS-ADPCM. |
| **HUD** | TDU1 dashboard dials and needle textures replace the corresponding donor vehicle textures. `ADDHUD` entries (scales/angles) replace the `AddHud` entries in the donor's `hud.ini`. |

The following components remain unchanged from the donor vehicle:

- Physics and database entry
- Dealer information and purchase price
- Collision data (`.dhk`)
- Torque curves
- Paint colors (`_color.2dm`, which are applied to `PAINT`)
- Rims

## Known Limitations

- **Doors do not open.** TDU1 does not have animated door definitions. When the dummy option is enabled, empty `DOOR_*` nodes are created at the donor vehicle's original door positions.
- **Wheel positioning** is taken from the TDU1 model, while vehicle physics remain unchanged from the donor. Choose a donor vehicle with a similar wheelbase and track width for the best results.
- **Skinned meshes**, such as convertible roofs, are imported in their default/rest pose.

## Validation & Compatibility

After writing each bank, the converter reads it back and performs validation checks, including:

- Pointer and offset integrity
- Triangle strip indices
- Material slots and their references to MBNK
- Primitive counts
- Additional structural consistency checks

If an error occurs, the conversion log and generated report should help identify the source of the problem.

**Note:** Although the generated banks are validated structurally, successful validation does not guarantee that every converted asset will work correctly in-game. Testing with actual game files is still required.

## Building

Requirements:
- Windows
- .NET 9 SDK

Build the project using:

```bash
dotnet build -c Release
```

Project file: `TDU1toTDU2Converter.csproj`